using System.Text.RegularExpressions;
using ShepherdTerm.Core.Services.Updates;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Keeps the GitHub workflows and release scripts from silently rotting: the paths, commands and
/// asset names they rely on must exist and agree with the app's updater.
/// </summary>
public class WorkflowFileTests
{
    private static readonly string Root = FindRepoRoot();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ShepherdTerm.sln")))
                return dir.FullName;
        }
        throw new InvalidOperationException("ShepherdTerm.sln not found above " + AppContext.BaseDirectory);
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root, Native(relative)));

    // The scripts name files with backslashes; the repository checkout may be on macOS/Linux.
    private static string Native(string relative) => relative.Replace('\\', Path.DirectorySeparatorChar);

    /// <summary>Minimal YAML sanity: no tabs, even indentation, top-level keys present.</summary>
    private static void ShouldBeSaneYaml(string yaml, params string[] topLevelKeys)
    {
        var lines = yaml.Replace("\r\n", "\n").Split('\n');
        lines.Should().NotContain(l => l.Contains('\t'), "YAML forbids tabs for indentation");
        foreach (var line in lines.Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')))
        {
            var indent = line.Length - line.TrimStart(' ').Length;
            (indent % 2).Should().Be(0, $"indentation must be even: \"{line}\"");
        }
        foreach (var key in topLevelKeys)
            lines.Should().Contain(l => l.StartsWith(key + ":", StringComparison.Ordinal), $"top-level key {key}");
    }

    private static void ActionsShouldBePinned(string yaml)
    {
        foreach (Match m in Regex.Matches(yaml, @"uses:\s*(\S+)"))
            m.Groups[1].Value.Should().MatchRegex(@"@(v\d+(\.\d+)*|[0-9a-f]{40})$", "actions must be pinned to a version or commit");
    }

    [Fact]
    public void Ci_BuildsAndTestsOnWindowsWithDotnet10()
    {
        var ci = Read(".github/workflows/ci.yml");
        ShouldBeSaneYaml(ci, "name", "on", "concurrency", "permissions", "jobs");
        ActionsShouldBePinned(ci);

        ci.Should().Contain("runs-on: windows-latest");
        ci.Should().Contain("dotnet-version: 10.0.x");
        ci.Should().Contain("actions/cache@");
        ci.Should().Contain("dotnet build ShepherdTerm.sln -c Release");
        ci.Should().Contain("dotnet test tests/ShepherdTerm.Tests -c Release").And.Contain("\"Category!=Live&Status!=KnownBug\"");
        ci.Should().Contain("dotnet test tests/ShepherdTerm.UiTests -c Release");
        ci.Should().Contain("actions/upload-artifact@").And.Contain(".trx");
        ci.Should().Contain("cancel-in-progress: true");
        ci.Should().MatchRegex(@"permissions:\s*\n\s+contents: read");
        ci.Should().NotContain("contents: write");
        ci.Should().MatchRegex(@"push:\s*\n\s+branches: \[main\]").And.MatchRegex(@"pull_request:\s*\n\s+branches: \[main\]");

        File.Exists(Path.Combine(Root, "ShepherdTerm.sln")).Should().BeTrue();
        Directory.Exists(Path.Combine(Root, "tests", "ShepherdTerm.Tests")).Should().BeTrue();
        Directory.Exists(Path.Combine(Root, "tests", "ShepherdTerm.UiTests")).Should().BeTrue();
    }

    [Fact]
    public void Release_RunsOnTagsAndPublishesZipAndChecksum()
    {
        var release = Read(".github/workflows/release.yml");
        ShouldBeSaneYaml(release, "name", "on", "permissions", "jobs");
        ActionsShouldBePinned(release);

        release.Should().MatchRegex(@"tags:\s*\['v\*'\]");
        release.Should().Contain("workflow_dispatch:");
        release.Should().Contain("contents: write");
        release.Should().Contain("fetch-depth: 0");
        release.Should().Contain("./scripts/build-release.ps1");
        release.Should().Contain("gh release create");
        release.Should().Contain("ShepherdTerm-$env:VERSION-win-x64.zip").And.Contain("ShepherdTerm-$env:VERSION-win-x64.zip.sha256");
        // Inputs reach the script through env, never pasted into the command line unvalidated.
        release.Should().Contain("INPUT_VERSION: ${{ inputs.version }}");
    }

    [Fact]
    public void BuildReleaseScript_PublishesSelfContainedWithTheTagVersion_AndShipsItsFiles()
    {
        var script = Read("scripts/build-release.ps1");

        script.Should().Contain("--self-contained true").And.Contain("-r win-x64").And.Contain("-p:Version=$Version");
        script.Should().Contain("-p:PublishReadyToRun=true", "app, CLI and daemon ship precompiled for a faster start");
        script.Should().NotContain("PublishSingleFile", "the daemon build id hashes the dlls next to the exe");
        foreach (var project in new[] { @"src\ShepherdTerm\ShepherdTerm.csproj", @"src\ShepherdTerm.Cli\ShepherdTerm.Cli.csproj", @"src\ShepherdTerm.Daemon\ShepherdTerm.Daemon.csproj" })
        {
            script.Should().Contain(project);
            File.Exists(Path.Combine(Root, Native(project))).Should().BeTrue(project);
        }
        foreach (var file in new[] { "README.md", "LICENSE", @"docs\teams-flow\sterm-teams-flow.zip", @"scripts\install-release.ps1" })
        {
            script.Should().Contain(file);
            File.Exists(Path.Combine(Root, Native(file))).Should().BeTrue(file);
        }
        script.Should().Contain("\"ShepherdTerm-$Version-win-x64\"").And.Contain("$zip.sha256");
    }

    [Fact]
    public void ReleaseAssetNames_AreWhatTheUpdaterLooksFor()
    {
        // build-release.ps1 names the files ShepherdTerm-<version>-win-x64.zip(.sha256).
        var release = ReleaseInfo.Parse("""
            { "tag_name": "v2.0.0", "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/v2.0.0",
              "assets": [ { "name": "ShepherdTerm-2.0.0-win-x64.zip", "browser_download_url": "https://github.com/a/b/c.zip" },
                          { "name": "ShepherdTerm-2.0.0-win-x64.zip.sha256", "browser_download_url": "https://github.com/a/b/c.zip.sha256" } ] }
            """)!;
        release.ZipAsset.Should().NotBeNull();
        release.ChecksumAsset.Should().NotBeNull();
    }

    [Fact]
    public void AvaloniaReleaseAssets_BuildsMacAndLinuxAssets_WithoutPublishing()
    {
        var wf = Read(".github/workflows/avalonia-release-macos.yml");
        ShouldBeSaneYaml(wf, "name", "on", "concurrency", "permissions", "jobs");
        ActionsShouldBePinned(wf);

        wf.Should().MatchRegex(@"push:\s*\n\s+branches: \[avalonia-port-2\]");
        wf.Should().Contain("workflow_dispatch:");
        wf.Should().MatchRegex(@"permissions:\s*\n\s+contents: read").And.NotContain("contents: write");
        wf.Should().Contain("rid: [osx-arm64, osx-x64]").And.Contain("runs-on: macos-latest");
        wf.Should().Contain("bash scripts/package-macos.sh \"$RID\" \"$VERSION\"");
        wf.Should().Contain("bash scripts/sign-macos.sh \"$RID\" \"$VERSION\"");
        wf.Should().Contain("bash scripts/package-linux.sh linux-x64 \"$VERSION\"");
        wf.Should().Contain("hdiutil attach -nobrowse").And.Contain("hdiutil detach").And.Contain("Contents/MacOS/ShepherdTermX");
        // Inputs and secrets only through env, the signing step guarded by an env check.
        wf.Should().Contain("INPUT_VERSION: ${{ inputs.version }}");
        foreach (var secret in new[] { "MACOS_CERT_P12_BASE64", "MACOS_CERT_PASSWORD", "MACOS_SIGN_IDENTITY", "APPLE_API_KEY_ID", "APPLE_API_ISSUER_ID", "APPLE_API_KEY_P8_BASE64" })
            wf.Should().Contain($"{secret}: ${{{{ secrets.{secret} }}}}");
        wf.Should().Contain("if [ -z \"$MACOS_CERT_P12_BASE64\" ]; then");
        wf.Should().NotMatchRegex(@"run:.*secrets\.", "secrets never appear in a command line");
        // Collects the assets, never creates tags or releases.
        wf.Should().Contain("name: release-assets").And.Contain("actions/download-artifact@").And.Contain("merge-multiple: true");
        var commands = string.Join("\n", wf.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        commands.Should().NotContain("gh release").And.NotContain("git tag").And.NotContain("git push");
        wf.Should().Contain("#   gh release upload");

        foreach (var script in new[] { "scripts/package-macos.sh", "scripts/macos-archive-lib.sh", "scripts/sign-macos.sh", "scripts/macos-entitlements.plist", "scripts/package-linux.sh" })
            File.Exists(Path.Combine(Root, Native(script))).Should().BeTrue(script);
    }

    [Fact]
    public void PackagingScripts_WriteTheAssetNamesTheUpdaterLooksFor()
    {
        var lib = Read("scripts/macos-archive-lib.sh");
        lib.Should().Contain("printf 'ShepherdTerm-%s-%s' \"$1\" \"$2\"");
        lib.Should().Contain("\"$base.zip\"").And.Contain("/$base.dmg\"").And.Contain("shasum -a 256");
        lib.Should().Contain("hdiutil create -volname \"Shepherd Term\"").And.Contain("ln -s /Applications");
        Read("scripts/package-macos.sh").Should().Contain("macos_make_dmg").And.Contain("macos_write_checksums").And.Contain("--self-contained true");
        var linux = Read("scripts/package-linux.sh");
        linux.Should().Contain("NAME=\"ShepherdTerm-$VERSION-$RID\"").And.Contain("$NAME.tar.gz.sha256").And.Contain("--self-contained true");
        linux.Should().Contain("shepherd-term.desktop").And.Contain("shepherd-term.png");

        var sign = Read("scripts/sign-macos.sh");
        sign.Should().Contain("--options runtime --timestamp").And.Contain("xcrun notarytool submit").And.Contain("xcrun stapler staple");
        sign.Should().Contain("exit 0", "without secrets the unsigned build carries on");
        var entitlements = Read("scripts/macos-entitlements.plist");
        entitlements.Should().Contain("com.apple.security.cs.allow-jit")
            .And.Contain("com.apple.security.cs.allow-unsigned-executable-memory")
            .And.Contain("com.apple.security.cs.disable-library-validation");

        var version = SemVersion.Parse("2.0.0")!;
        foreach (var (rid, ext) in new[] { ("osx-arm64", ".dmg"), ("osx-x64", ".zip"), ("linux-x64", ".tar.gz") })
        {
            var name = UpdatePlatform.AssetName(version, rid, ext);
            var release = ReleaseInfo.Parse($$"""
                { "tag_name": "v2.0.0", "html_url": "https://github.com/TalRemez/shepherd-term/releases/tag/v2.0.0",
                  "assets": [ { "name": "{{name}}", "browser_download_url": "https://github.com/a/b/{{name}}" },
                              { "name": "{{name}}.sha256", "browser_download_url": "https://github.com/a/b/{{name}}.sha256" } ] }
                """)!;
            release.ChecksumFor(release.AssetFor(rid, ext)).Should().NotBeNull(name);
            release.ZipAsset.Should().BeNull("only the Windows zip is installed in-app");
        }
    }

    [Fact]
    public void OnlyReleaseYml_MayWriteRepositoryContents()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(Root, ".github", "workflows"), "*.yml"))
        {
            if (Path.GetFileName(file) == "release.yml")
                continue;
            File.ReadAllText(file).Should().NotContain("contents: write", Path.GetFileName(file));
        }
    }

    [Fact]
    public void Version_IsDefinedOnceForAllProjects()
    {
        Read("Directory.Build.props").Should().MatchRegex(@"<Version>\d+\.\d+\.\d+</Version>");
        foreach (var csproj in Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories))
            File.ReadAllText(csproj).Should().NotContain("<Version>", $"{Path.GetFileName(csproj)} must not override the shared version");
    }

    [Fact]
    public void InstallScripts_ShareTheInstallSteps()
    {
        Read("scripts/install.ps1").Should().Contain("install-release.ps1").And.Contain("FromDirectory");
        var installRelease = Read("scripts/install-release.ps1");
        installRelease.Should().Contain("Get-FileHash -Algorithm SHA256");
        installRelease.Should().Contain("refusing to install");
        installRelease.Should().Contain("re-run with -Force");
        installRelease.Should().Contain("Start-Process explorer.exe");
        installRelease.Should().Contain(UpdateService.DefaultRepository);
    }

    [Fact]
    public void InstallScripts_SwitchOverFromCmux_OnlyWhenAskedAndKeepTheData()
    {
        var install = Read("scripts/install.ps1");
        install.Should().Contain("[switch]$UninstallLegacyCmux").And.Contain("UninstallLegacyCmux = $UninstallLegacyCmux");
        var installRelease = Read("scripts/install-release.ps1");
        installRelease.Should().Contain("[switch]$UninstallLegacyCmux");
        installRelease.Should().Contain("if ($UninstallLegacyCmux) {");
        installRelease.Should().Contain("'Programs\\cmux'").And.Contain("'Programs\\ShepherdTerm'");
        installRelease.Should().Contain("Get-ProcessesIn @('cmuxw', 'cmux-daemon', 'cmux') $LegacyInstallDir", "only cmux processes from the old install folder are stopped");
        installRelease.Should().Contain("Remove-Item -LiteralPath $LegacyInstallDir -Recurse -Force");
        installRelease.Should().NotMatchRegex(@"Remove-Item[^\n]*LOCALAPPDATA[^\n]*'cmux'", "the cmux data folder is kept as a backup");
        installRelease.Should().Contain("'Shepherd Term.lnk'");
        // Relaunch only after the switch-over (the new app then also serves the old "cmux" pipe).
        installRelease.IndexOf("if ($Launch)", StringComparison.Ordinal).Should().BeGreaterThan(installRelease.IndexOf("if ($UninstallLegacyCmux) {", StringComparison.Ordinal));
    }

    [Fact]
    public void Release_ShipsTheDeprecatedCmuxExe()
    {
        Read("scripts/build-release.ps1").Should().Contain("'cmux.exe'");
        Read(@"src\ShepherdTerm.Cli\ShepherdTerm.Cli.csproj").Should().Contain("DestinationFiles=\"$(PublishDir)cmux.exe\"");
    }

    [Fact]
    public void Pages_UploadsAndDeploysInSeparateJobs()
    {
        // In one job, deploy-pages ran right after the upload and intermittently found no "github-pages" artifact.
        var pages = Read(".github/workflows/pages.yml");
        ShouldBeSaneYaml(pages, "name", "on", "permissions", "jobs");
        ActionsShouldBePinned(pages);
        pages.Should().Contain("  build:").And.Contain("  deploy:").And.Contain("needs: build");
        pages.Should().Contain("actions: read").And.Contain("pages: write").And.Contain("id-token: write");
        var deploy = pages[pages.IndexOf("  deploy:", StringComparison.Ordinal)..];
        deploy.Should().Contain("actions/deploy-pages@").And.Contain("name: github-pages").And.NotContain("upload-pages-artifact");
        var build = pages[pages.IndexOf("  build:", StringComparison.Ordinal)..pages.IndexOf("  deploy:", StringComparison.Ordinal)];
        build.Should().Contain("actions/upload-pages-artifact@").And.Contain("actions/configure-pages@").And.NotContain("deploy-pages");
    }

    [Fact]
    public void Readme_HasTheCiBadgeAndReleaseInstructions()
    {
        var readme = Read("README.md");
        readme.Should().Contain("actions/workflows/ci.yml/badge.svg");
        readme.Should().Contain("install-release.ps1");
        readme.Should().Contain("git tag v");
    }
}
