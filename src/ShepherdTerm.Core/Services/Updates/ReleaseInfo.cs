using System.Text.Json;

namespace ShepherdTerm.Core.Services.Updates;

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Digest);

/// <summary>The parts of a GitHub release (<c>GET /repos/{owner}/{repo}/releases/latest</c>) the updater uses.</summary>
public sealed record ReleaseInfo(
    string TagName,
    SemVersion Version,
    string? Name,
    string HtmlUrl,
    string? Body,
    bool Prerelease,
    bool Draft,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>The release zip (<c>ShepherdTerm-&lt;version&gt;-win-x64.zip</c>), or null.</summary>
    public ReleaseAsset? ZipAsset =>
        Assets.FirstOrDefault(a => a.Name.StartsWith("ShepherdTerm-", StringComparison.OrdinalIgnoreCase)
                                   && a.Name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase));

    /// <summary>The checksum file published next to the zip (<c>&lt;zip&gt;.sha256</c>), or null.</summary>
    public ReleaseAsset? ChecksumAsset => ZipAsset is { } zip
        ? Assets.FirstOrDefault(a => string.Equals(a.Name, zip.Name + ".sha256", StringComparison.OrdinalIgnoreCase))
        : null;

    /// <summary>
    /// The asset <c>ShepherdTerm-&lt;version&gt;-&lt;rid&gt;&lt;extension&gt;</c> (e.g. <c>osx-arm64</c> +
    /// <c>.dmg</c>), or null. <paramref name="rid"/> is a whole RID (<see cref="UpdatePlatform"/>);
    /// <paramref name="extension"/> includes the dot. For <c>win-x64</c> + <c>.zip</c> this is <see cref="ZipAsset"/>.
    /// </summary>
    public ReleaseAsset? AssetFor(string rid, string extension)
    {
        if (string.IsNullOrWhiteSpace(rid) || string.IsNullOrWhiteSpace(extension) || !extension.StartsWith('.'))
            return null;
        var suffix = "-" + rid + extension;
        return Assets.FirstOrDefault(a => a.Name.StartsWith("ShepherdTerm-", StringComparison.OrdinalIgnoreCase)
                                          && a.Name.Length > "ShepherdTerm-".Length + suffix.Length
                                          && a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The checksum file published next to <paramref name="asset"/> (<c>&lt;asset&gt;.sha256</c>), or null.</summary>
    public ReleaseAsset? ChecksumFor(ReleaseAsset? asset) => asset is null
        ? null
        : Assets.FirstOrDefault(a => string.Equals(a.Name, asset.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Parses the GitHub API JSON. Returns null for anything unusable: malformed JSON, a missing or
    /// non-version tag, drafts, or a release page outside https://github.com.
    /// </summary>
    public static ReleaseInfo? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var tag = GetString(root, "tag_name");
            if (tag == null || !SemVersion.TryParse(tag, out var version))
                return null;
            if (GetBool(root, "draft"))
                return null;

            var htmlUrl = GetString(root, "html_url") ?? "";
            if (!IsHttpsUrl(htmlUrl, "github.com"))
                htmlUrl = "";

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = GetString(a, "name");
                    var url = GetString(a, "browser_download_url");
                    if (string.IsNullOrEmpty(name) || url == null || !IsHttpsUrl(url, null))
                        continue;
                    var size = a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var n) ? n : 0;
                    assets.Add(new ReleaseAsset(name, url, size, GetString(a, "digest")));
                }
            }

            DateTimeOffset? published = null;
            if (GetString(root, "published_at") is { } p && DateTimeOffset.TryParse(p, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt))
                published = dt;

            return new ReleaseInfo(tag, version, GetString(root, "name"), htmlUrl, GetString(root, "body"),
                GetBool(root, "prerelease"), false, published, assets);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool IsHttpsUrl(string url, string? host) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (host == null || string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase));

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
