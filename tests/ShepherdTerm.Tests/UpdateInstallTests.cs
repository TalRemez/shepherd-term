using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ShepherdTerm.Core.Services.Updates;
using FluentAssertions;
using Xunit;
using static ShepherdTerm.Tests.UpdateServiceTests;

namespace ShepherdTerm.Tests;

/// <summary>
/// Installing an update: SHA-256 verification, download + extract (fake HTTP, temp folders only),
/// the generated updater script (quoting, no injection, daemon branches) and the daemon policy.
/// Nothing here touches the real install, the user's Shepherd Term or its daemon.
/// </summary>
public sealed class UpdateInstallTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "sterm-update-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public UpdateInstallTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    // ── SHA-256 ─────────────────────────────────────────────────

    private const string Hash = "f418ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931";

    [Theory]
    [InlineData(Hash)]
    [InlineData(Hash + "  ShepherdTerm-1.2.3-win-x64.zip")]
    [InlineData(Hash + " *ShepherdTerm-1.2.3-win-x64.zip\n")]
    [InlineData("F418AE83E63046A94A7B5F3A44BF3A169F66E689164856ECEE02547131C73931  ShepherdTerm-1.2.3-win-x64.zip")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  other.zip\n" + Hash + "  ShepherdTerm-1.2.3-win-x64.zip")]
    public void ChecksumFile_Parse_AcceptsSha256sumFormats(string text)
    {
        Sha256Checksum.TryParse(text, "ShepherdTerm-1.2.3-win-x64.zip", out var hash).Should().BeTrue();
        hash.Should().Be(Hash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("f418ae83  ShepherdTerm-1.2.3-win-x64.zip")]
    [InlineData(Hash + "  some-other-file.zip")]
    [InlineData("zz18ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931")]
    public void ChecksumFile_Parse_RejectsMissingOrForeignHashes(string text)
    {
        Sha256Checksum.TryParse(text, "ShepherdTerm-1.2.3-win-x64.zip", out _).Should().BeFalse();
    }

    [Fact]
    public void Verify_PassesForTheRightHash_FailsOtherwise()
    {
        var path = Path.Combine(_temp, "a.bin");
        File.WriteAllText(path, "hello");
        var right = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("hello")));

        Sha256Checksum.Verify(path, right).Should().BeTrue();
        Sha256Checksum.Verify(path, right.ToUpperInvariant()).Should().BeTrue();
        Sha256Checksum.Verify(path, Hash).Should().BeFalse();
        Sha256Checksum.Verify(path, "").Should().BeFalse();
    }

    // ── Download ────────────────────────────────────────────────

    private static byte[] MakeZip(params string[] names)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write("content of " + name);
            }
        }
        return ms.ToArray();
    }

    private static readonly string[] AllExes = ["ShepherdTerm.exe", "sterm.exe", "sterm-daemon.exe", "ShepherdTerm.Core.dll"];

    private (FakeHandler Handler, UpdateDownloader Downloader) Server(byte[] zip, string checksumText)
    {
        var handler = new FakeHandler
        {
            Fallback = req => req.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksumText) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
        };
        return (handler, new UpdateDownloader(new HttpClient(handler), SemVersion.Parse("1.0.6")!));
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    [Fact]
    public async Task Download_VerifiedZip_IsExtracted()
    {
        var zip = MakeZip(AllExes);
        var (handler, downloader) = Server(zip, $"{Sha(zip)}  ShepherdTerm-1.2.3-win-x64.zip\n");
        var release = ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!;

        var result = await downloader.DownloadAsync(release, Path.Combine(_temp, "work"));

        result.Error.Should().BeNull();
        result.Success.Should().BeTrue();
        File.ReadAllText(Path.Combine(result.ExtractedDirectory!, "ShepherdTerm.exe")).Should().Be("content of ShepherdTerm.exe");
        handler.Requests.Should().OnlyContain(r => r.RequestUri!.Scheme == "https");
    }

    [Fact]
    public async Task Download_ChecksumMismatch_IsRefused_AndTheZipDeleted()
    {
        var zip = MakeZip(AllExes);
        var (_, downloader) = Server(zip, $"{Hash}  ShepherdTerm-1.2.3-win-x64.zip\n");
        var work = Path.Combine(_temp, "work");

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!, work);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("SHA-256 mismatch");
        File.Exists(Path.Combine(work, "ShepherdTerm-1.2.3-win-x64.zip")).Should().BeFalse();
        Directory.Exists(Path.Combine(work, "files")).Should().BeFalse();
    }

    [Fact]
    public async Task Download_MissingChecksumAsset_IsRefusedBeforeDownloading()
    {
        var (handler, downloader) = Server(MakeZip(AllExes), "");

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3", withChecksum: false))!, Path.Combine(_temp, "w"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain(".sha256");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Download_ChecksumFileWithoutOurHash_IsRefused()
    {
        var zip = MakeZip(AllExes);
        var (_, downloader) = Server(zip, $"{Sha(zip)}  something-else.zip\n");

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!, Path.Combine(_temp, "w"));

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Download_GitHubDigestMismatch_IsRefused()
    {
        var zip = MakeZip(AllExes);
        var (_, downloader) = Server(zip, $"{Sha(zip)}  ShepherdTerm-1.2.3-win-x64.zip\n");

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3", zipDigest: "sha256:" + Hash))!, Path.Combine(_temp, "w"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("digest");
    }

    [Fact]
    public async Task Download_ZipWithoutTheExecutables_IsRefused()
    {
        var zip = MakeZip("README.md");
        var (_, downloader) = Server(zip, Sha(zip));

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!, Path.Combine(_temp, "w"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("ShepherdTerm.exe");
    }

    [Fact]
    public async Task Download_HttpError_NeverThrows()
    {
        var handler = new FakeHandler { Fallback = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        var downloader = new UpdateDownloader(new HttpClient(handler), SemVersion.Parse("1.0.6")!);

        var result = await downloader.DownloadAsync(ReleaseInfo.Parse(ShepherdReleaseJson("v1.2.3"))!, Path.Combine(_temp, "w"));

        result.Success.Should().BeFalse();
    }

    // ── Updater script ──────────────────────────────────────────

    [Theory]
    [InlineData(@"C:\Users\me\ShepherdTerm", @"'C:\Users\me\ShepherdTerm'")]
    [InlineData(@"C:\Users\O'Brien\ShepherdTerm", @"'C:\Users\O''Brien\ShepherdTerm'")]
    [InlineData("C:\\$env:x\\`(calc)", "'C:\\$env:x\\`(calc)'")]
    public void Quote_MakesSingleQuotedLiterals(string value, string expected)
    {
        UpdaterScriptBuilder.Quote(value).Should().Be(expected);
    }

    [Fact]
    public void Quote_DoublesTypographicQuotes_ThatPowerShellTreatsAsQuotes()
    {
        foreach (var q in new[] { '\x2018', '\x2019', '\x201A', '\x201B' })
            UpdaterScriptBuilder.Quote("a" + q + "b").Should().Be("'a" + q + q + "b'");
    }

    [Fact]
    public void Quote_RejectsNul()
    {
        var act = () => UpdaterScriptBuilder.Quote("a\0b");
        act.Should().Throw<ArgumentException>();
    }

    private UpdaterScriptOptions Options(UpdaterDaemonAction action = UpdaterDaemonAction.StopIdle,
        string? source = null, string? target = null, string version = "1.2.3") =>
        new(source ?? Path.Combine(_temp, "sterm-update-1.2.3", "files"),
            target ?? Path.Combine(_temp, "Programs", "ShepherdTerm"),
            4242, action, Path.Combine(_temp, "sterm-update.log"), version);

    [Fact]
    public void Script_WaitsForTheApp_CopiesAndRelaunchesThroughExplorer()
    {
        var script = UpdaterScriptBuilder.Build(Options());

        script.Should().Contain("$appPid = 4242");
        script.Should().Contain("WaitForExit(");
        script.Should().Contain("Copy-Item -Destination $target -Recurse -Force");
        script.Should().Contain("Start-Process explorer.exe");
        script.Should().Contain(UpdaterScriptBuilder.Quote(Path.Combine(_temp, "Programs", "ShepherdTerm")));
    }

    [Fact]
    public void Script_StopIdle_StopsTheDaemon()
    {
        var script = UpdaterScriptBuilder.Build(Options(UpdaterDaemonAction.StopIdle));
        script.Should().Contain("$daemons | Stop-Process -Force").And.Contain("idle");
    }

    [Fact]
    public void Script_StopConfirmed_StopsTheDaemon()
    {
        var script = UpdaterScriptBuilder.Build(Options(UpdaterDaemonAction.StopConfirmed));
        script.Should().Contain("$daemons | Stop-Process -Force").And.Contain("confirmed by the user");
    }

    [Fact]
    public void Script_LeaveRunning_NeverStopsADaemon_AndCancels()
    {
        var script = UpdaterScriptBuilder.Build(Options(UpdaterDaemonAction.LeaveRunning));
        script.Should().NotContain("$daemons | Stop-Process");
        script.Should().Contain("update cancelled, nothing changed");
    }

    [Fact]
    public void Script_OnlyStopsProcessesFromTheInstallFolder()
    {
        var script = UpdaterScriptBuilder.Build(Options());
        script.Should().Contain("$_.Path.StartsWith($targetFull, [StringComparison]::OrdinalIgnoreCase)");
        script.Should().NotContain("Stop-Process -Name");
    }

    [Theory]
    [InlineData("1.2.3; Remove-Item C:\\ -Recurse")]
    [InlineData("1.2.3'")]
    [InlineData("")]
    public void Script_RejectsNonVersionStrings(string version)
    {
        var act = () => UpdaterScriptBuilder.Build(Options(version: version));
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Script_RejectsRelativePathsAndBadPids()
    {
        FluentActions.Invoking(() => UpdaterScriptBuilder.Build(Options(target: @"Shepherd Term\here"))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => UpdaterScriptBuilder.Build(Options() with { AppProcessId = 0 })).Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// Hostile install paths must come out of PowerShell's parser as plain string constants equal to
    /// the input: parsed with the real parser (powershell.exe, parse only, nothing is executed).
    /// </summary>
    [Fact]
    [Trait("OS", "Windows")]
    public void Script_HostilePaths_ParseAsPlainStrings()
    {
        if (!OperatingSystem.IsWindows()) return; // needs Windows PowerShell's parser (powershell.exe)
        var hostileTarget = Path.Combine(_temp, "x'; Start-Process calc; '\x2019; $(calc) `n \"y\" [z]");
        var hostileSource = Path.Combine(_temp, "src$env:TEMP'+'z");
        var scriptPath = Path.Combine(_temp, "update.ps1");
        UpdaterScriptBuilder.Write(scriptPath, Options(source: hostileSource, target: hostileTarget));

        const string probe = """
            $errors = $null; $tokens = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($env:STERM_SCRIPT, [ref]$tokens, [ref]$errors)
            if ($errors.Count) { 'ERRORS ' + ($errors -join '; '); exit }
            foreach ($a in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Parent -eq $ast.EndBlock }, $false)) {
                $name = $a.Left.VariablePath.UserPath
                $right = $a.Right.Expression
                $kind = $right.GetType().Name
                if ($right -is [System.Management.Automation.Language.StringConstantExpressionAst]) { $kind += ':' + $right.StringConstantType }
                [Console]::Out.WriteLine("$name|$kind|" + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$right.SafeGetValue())))
            }
            """;
        var probePath = Path.Combine(_temp, "probe.ps1");
        File.WriteAllText(probePath, probe, new UTF8Encoding(true));
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", probePath })
            psi.ArgumentList.Add(a);
        psi.Environment["STERM_SCRIPT"] = scriptPath;
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000).Should().BeTrue();

        output.Should().NotContain("ERRORS");
        output.Should().Contain("target|", p.StandardError.ReadToEnd());
        var values = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('|'))
            .Where(parts => parts.Length == 3)
            .ToDictionary(parts => parts[0], parts => (Kind: parts[1], Value: Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]))));

        values["target"].Should().Be(("StringConstantExpressionAst:SingleQuoted", hostileTarget));
        values["source"].Should().Be(("StringConstantExpressionAst:SingleQuoted", hostileSource));
        values["version"].Kind.Should().Be("StringConstantExpressionAst:SingleQuoted");
    }

    [Fact]
    public void Write_UsesUtf8Bom_ForWindowsPowerShell()
    {
        var path = Path.Combine(_temp, "u.ps1");
        UpdaterScriptBuilder.Write(path, Options(target: Path.Combine(_temp, "Jos\x00e9")));
        File.ReadAllBytes(path).Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
    }

    [Fact]
    public void StartInfo_RunsHiddenWithTheScriptAsOneArgument()
    {
        var psi = UpdaterScriptBuilder.CreateStartInfo(@"C:\Temp\ShepherdTerm update\update.ps1");

        psi.FileName.Should().Be("powershell.exe");
        psi.CreateNoWindow.Should().BeTrue();
        psi.ArgumentList.Should().ContainInOrder("-File", @"C:\Temp\ShepherdTerm update\update.ps1");
        psi.ArgumentList.Should().Contain("-NoProfile");
    }

    [Theory]
    [InlineData(@"C:\src\ShepherdTerm\src\ShepherdTerm\bin\Debug\net10.0-windows10.0.17763.0", true)]
    [InlineData(@"C:\src\ShepherdTerm\src\ShepherdTerm\bin\Release\net10.0-windows10.0.17763.0\", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\ShepherdTerm", false)]
    [InlineData(@"D:\Tools\ShepherdTerm", false)]
    public void IsDevelopmentBuild(string dir, bool expected)
    {
        UpdaterScriptBuilder.IsDevelopmentBuild(dir).Should().Be(expected);
    }

    // ── Daemon policy ───────────────────────────────────────────

    [Fact]
    public void DaemonPolicy_NoDaemon_LeavesAnyDaemonAlone_WithoutAsking()
    {
        var asked = false;
        UpdaterDaemonPolicy.Decide(false, null, () => asked = true).Should().Be(UpdaterDaemonAction.LeaveRunning);
        asked.Should().BeFalse();
    }

    [Fact]
    public void DaemonPolicy_NoLiveSessions_StopsWithoutAsking()
    {
        var asked = false;
        UpdaterDaemonPolicy.Decide(true, 0, () => asked = true).Should().Be(UpdaterDaemonAction.StopIdle);
        asked.Should().BeFalse();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(null)]
    public void DaemonPolicy_LiveOrUnknownSessions_AsksFirst(int? live)
    {
        UpdaterDaemonPolicy.Decide(true, live, () => true).Should().Be(UpdaterDaemonAction.StopConfirmed);
        UpdaterDaemonPolicy.Decide(true, live, () => false).Should().BeNull("declining cancels the update");
    }

    [Fact]
    public void DaemonPolicy_WarningText()
    {
        UpdaterDaemonPolicy.RestartWarning.Should().Contain("agents will be closed").And.Contain("resume them after");
    }
}
