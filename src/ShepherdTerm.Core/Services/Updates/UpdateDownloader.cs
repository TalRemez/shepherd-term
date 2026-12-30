using System.IO.Compression;
using System.Security.Cryptography;

namespace ShepherdTerm.Core.Services.Updates;

/// <summary>SHA-256 helpers for release zips and their <c>.sha256</c> files.</summary>
public static class Sha256Checksum
{
    /// <summary>
    /// Reads the expected hash from a checksum file: <c>&lt;hex&gt;</c>, <c>&lt;hex&gt;  &lt;name&gt;</c>
    /// (sha256sum) or <c>&lt;hex&gt; *&lt;name&gt;</c>. A line naming another file is ignored.
    /// </summary>
    public static bool TryParse(string? text, string fileName, out string hash)
    {
        hash = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (!IsSha256Hex(parts[0])) continue;
            if (parts.Length == 2)
            {
                var name = parts[1].Trim().TrimStart('*');
                if (!string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            hash = parts[0].ToLowerInvariant();
            return true;
        }
        return false;
    }

    public static bool IsSha256Hex(string s) => s.Length == 64 && s.All(char.IsAsciiHexDigit);

    public static string ComputeFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>True when the file's SHA-256 equals <paramref name="expectedHex"/> (case-insensitive).</summary>
    public static bool Verify(string path, string expectedHex) =>
        IsSha256Hex(expectedHex) && string.Equals(ComputeFile(path), expectedHex, StringComparison.OrdinalIgnoreCase);
}

public sealed record UpdateDownloadResult(bool Success, string? ExtractedDirectory, string? Error)
{
    public static UpdateDownloadResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// Downloads a release zip into a work folder, verifies it against the release's <c>.sha256</c>
/// asset (refuses when the checksum asset is missing or doesn't match, and also checks GitHub's
/// own <c>digest</c> when the API provides one), then extracts it. Never throws.
/// </summary>
public sealed class UpdateDownloader(HttpClient http, SemVersion currentVersion)
{
    /// <summary>The executables a release must contain.</summary>
    public static readonly string[] RequiredFiles = ["ShepherdTerm.exe", "sterm.exe", "sterm-daemon.exe"];

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public async Task<UpdateDownloadResult> DownloadAsync(ReleaseInfo release, string workDirectory, CancellationToken cancellationToken = default)
    {
        var zip = release.ZipAsset;
        if (zip == null)
            return UpdateDownloadResult.Fail($"Release {release.TagName} has no ShepherdTerm-*-win-x64.zip asset.");
        var checksum = release.ChecksumAsset;
        if (checksum == null)
            return UpdateDownloadResult.Fail($"Release {release.TagName} has no {zip.Name}.sha256 asset; refusing to install an unverified download.");
        if (zip.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || zip.Name.Contains("..", StringComparison.Ordinal))
            return UpdateDownloadResult.Fail("The release asset has an invalid file name.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            var checksumText = await GetStringAsync(checksum.DownloadUrl, timeout.Token).ConfigureAwait(false);
            if (!Sha256Checksum.TryParse(checksumText, zip.Name, out var expected))
                return UpdateDownloadResult.Fail($"{checksum.Name} does not contain a SHA-256 for {zip.Name}; refusing to install.");

            Directory.CreateDirectory(workDirectory);
            var zipPath = Path.Combine(workDirectory, zip.Name);
            await DownloadFileAsync(zip.DownloadUrl, zipPath, timeout.Token).ConfigureAwait(false);

            var actual = Sha256Checksum.ComputeFile(zipPath);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(zipPath);
                return UpdateDownloadResult.Fail($"SHA-256 mismatch for {zip.Name} (expected {expected[..12]}…, got {actual[..12]}…); the download was deleted.");
            }
            if (zip.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(digest["sha256:".Length..], actual, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(zipPath);
                return UpdateDownloadResult.Fail($"{zip.Name} does not match GitHub's recorded digest; the download was deleted.");
            }

            var extractDir = Path.Combine(workDirectory, "files");
            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, recursive: true);
            // ExtractToDirectory rejects entries that would land outside extractDir.
            ZipFile.ExtractToDirectory(zipPath, extractDir);

            var missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(extractDir, f))).ToList();
            if (missing.Count > 0)
                return UpdateDownloadResult.Fail($"The release zip is missing {string.Join(", ", missing)}.");

            return new UpdateDownloadResult(true, extractDir, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UpdateDownloadResult.Fail("The download timed out.");
        }
        catch (OperationCanceledException)
        {
            return UpdateDownloadResult.Fail("Cancelled.");
        }
        catch (Exception ex)
        {
            return UpdateDownloadResult.Fail($"Download failed ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    private HttpRequestMessage NewRequest(string url)
    {
        if (!ReleaseInfo.IsHttpsUrl(url, null))
            throw new InvalidOperationException("Only https downloads are allowed.");
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("shepherd-term", currentVersion.ToString()));
        return request;
    }

    private async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var request = NewRequest(url);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(string url, string path, CancellationToken ct)
    {
        using var request = NewRequest(url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(target, ct).ConfigureAwait(false);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
