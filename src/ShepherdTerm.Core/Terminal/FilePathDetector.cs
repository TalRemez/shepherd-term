using System.Globalization;
using System.Text.RegularExpressions;

namespace ShepherdTerm.Core.Terminal;

/// <summary>A file path found in a terminal row. Columns are cell columns (inclusive end, line/col suffix included).</summary>
public sealed record FilePathMatch(int StartCol, int EndCol, string Path, int? Line, int? Column);

/// <summary>A resolved, absolute file link target.</summary>
public sealed record FileLinkTarget(string FullPath, int? Line, int? Column, bool Exists, bool IsDirectory);

/// <summary>
/// Finds file paths in terminal rows for Ctrl+hover / Ctrl+click: <c>C:\a\b.cs</c>, <c>C:/a/b.cs</c>,
/// Git Bash <c>/c/Users/…</c>, <c>~/x</c>, <c>./x</c>, relative <c>src/foo.cs</c> / <c>src\foo.cs</c>,
/// bare <c>foo.py</c> with a known extension, plus <c>:12</c>, <c>:12:5</c>, <c>(12,5)</c> (MSBuild) and
/// <c>:line 12</c> (.NET stack traces). Works on the one-char-per-cell row text of
/// <see cref="UrlDetector.GetRowText(TerminalBuffer,int)"/>, so match indexes are cell columns even
/// with wide characters (their <see cref="UrlDetector.WideContinuation"/> placeholder is allowed
/// inside a path and removed from the reported text). URLs are not paths.
/// </summary>
public static partial class FilePathDetector
{
    // Same shape as the highlight engine's path rule (HighlightRules.Paths), plus backslash
    // separators for relative paths and the wide-char placeholder inside segments.
    private const string KnownExt =
        "cs|csproj|sln|slnx|props|targets|xaml|resx|py|pyi|ipynb|js|mjs|cjs|ts|mts|tsx|jsx|json|jsonc|md|txt|ya?ml|toml|xml|html?|" +
        "css|scss|go|rs|java|kt|kts|c|h|cc|cpp|hpp|rb|php|sh|bash|zsh|ps1|psm1|psd1|bat|cmd|sql|lock|cfg|ini|conf|log|" +
        "swift|vue|svelte|dart|lua|ex|exs|gradle|tf|proto|graphql|csv|exe|dll|zip|png|jpg|svg|diff|patch";
    private const string Seg = @"[\w.@+~\-\uFFFF]";
    private const string SegEnd = @"[\w@+~\-\uFFFF]";
    private const string Sep = @"[\\/]";
    private const string NoPathBefore = @"(?<![\w.~/\\:@+\-\uFFFF])";
    private const string PathBody =
        @"\b[A-Za-z]:" + Sep + "(?:" + Seg + "+" + Sep + ")*(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "/(?:" + Seg + "+/)+(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "/" + SegEnd + Seg + @"*\.(?:" + KnownExt + @")\b" +
        "|" + NoPathBefore + @"(?:~|\.{1,2})" + Sep + "(?:" + Seg + "+" + Sep + ")*(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + "(?:" + Seg + "+" + Sep + ")+" + SegEnd + Seg + @"*\.[A-Za-z][A-Za-z0-9]{0,9}\b" +
        "|" + NoPathBefore + @"[A-Za-z_][\w.@+\-]*" + Sep + @"(?:[A-Za-z_.][\w.@+\-]*" + Sep + ")+(?:" + Seg + "*" + SegEnd + ")?" +
        "|" + NoPathBefore + SegEnd + Seg + @"*\.(?:" + KnownExt + @")\b" +
        "|" + NoPathBefore + SegEnd + Seg + @"*\.[A-Za-z]\w*(?=[:(]\d)";
    private const string Suffix =
        @"(?::line[ ](?<l1>\d{1,7})|:(?<l2>\d{1,7})(?::(?<c2>\d{1,7}))?|\((?<l3>\d{1,7})(?:,[ ]?(?<c3>\d{1,7}))?\))?";

    [GeneratedRegex("(?<path>" + PathBody + ")" + Suffix, RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    private static partial Regex PathPattern();

    /// <summary>Paths in a one-char-per-cell row text, left to right.</summary>
    public static List<FilePathMatch> FindPaths(string rowText)
    {
        var results = new List<FilePathMatch>();
        if (string.IsNullOrWhiteSpace(rowText))
            return results;

        List<(int startCol, int endCol, string url)>? urls = null;
        if (rowText.Contains("://", StringComparison.Ordinal))
            urls = UrlDetector.FindUrls(rowText);

        MatchCollection matches;
        try
        {
            try
            {
                matches = PathPattern().Matches(rowText);
                _ = matches.Count;
            }
            catch (RegexMatchTimeoutException)
            {
                // The first time the regex takes a new code path the JIT compiles helpers inside
                // the timed region (same as HighlightRuleSet): one retry tells that apart from a
                // pathological row.
                matches = PathPattern().Matches(rowText);
                _ = matches.Count;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Pathological row: no links rather than a stalled UI thread.
            return results;
        }

        foreach (Match m in matches)
        {
            int start = m.Index;
            int end = m.Index + m.Length - 1;
            if (urls != null && urls.Exists(u => start <= u.endCol && end >= u.startCol))
                continue;

            var path = m.Groups["path"].Value.Replace(UrlDetector.WideContinuation.ToString(), "");
            if (path.Length < 2 || path is "./" or "../" or "~/")
                continue;

            int? line = Number(m, "l1") ?? Number(m, "l2") ?? Number(m, "l3");
            int? col = Number(m, "c2") ?? Number(m, "c3");
            results.Add(new FilePathMatch(start, end, path, line, col));
        }

        return results;
    }

    /// <summary>The path at a cell column, or null.</summary>
    public static FilePathMatch? FindAt(string rowText, int col)
    {
        foreach (var match in FindPaths(rowText))
            if (col >= match.StartCol && col <= match.EndCol)
                return match;
        return null;
    }

    private static int? Number(Match m, string group)
    {
        var g = m.Groups[group];
        return g.Success && int.TryParse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    /// <summary>
    /// Resolves a detected path to an absolute Windows path: Git Bash <c>/c/x</c> and WSL
    /// <c>/mnt/c/x</c> become <c>C:\x</c>, <c>~</c> is the user profile, relative paths are resolved
    /// against <paramref name="workingDirectory"/> (the pane's cwd from OSC 7 / 9;9, itself possibly
    /// in Git Bash form). Null when it can't be resolved (relative path, unknown cwd; invalid path).
    /// On macOS/Linux (<paramref name="os"/>, default this OS) paths stay POSIX paths: <c>~</c> is the
    /// home folder, relative paths resolve against an absolute cwd, <c>.</c>/<c>..</c> are folded.
    /// </summary>
    public static string? Resolve(string path, string? workingDirectory, string? homeDirectory = null, Platform.OsKind? os = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if ((os ?? Platform.HostOs.Current) != Platform.OsKind.Windows)
            return ResolveUnix(path.Trim(), workingDirectory?.Trim(), homeDirectory);

        try
        {
            var p = ToWindowsPath(path.Trim(), homeDirectory);
            if (System.IO.Path.IsPathFullyQualified(p))
                return Normalize(System.IO.Path.GetFullPath(p));

            var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? null : ToWindowsPath(workingDirectory.Trim(), homeDirectory);
            if (cwd == null || !System.IO.Path.IsPathFullyQualified(cwd))
                return null;

            // Rooted but not qualified ("\x", "/usr/x"): on the cwd's drive, like cmd does.
            return Normalize(System.IO.Path.GetFullPath(p, cwd));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
        {
            return null;
        }
    }

    private static string? ResolveUnix(string p, string? cwd, string? home)
    {
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal))
        {
            home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                return null;
            p = home.TrimEnd('/') + (p.Length > 1 ? p[1..] : "");
        }
        if (!p.StartsWith('/'))
        {
            if (string.IsNullOrEmpty(cwd) || !cwd.StartsWith('/'))
                return null;
            p = cwd.TrimEnd('/') + "/" + p;
        }

        // Fold "." and ".." without touching the file system (symlinks stay as written).
        var parts = new List<string>();
        foreach (var part in p.Split('/'))
        {
            if (part.Length == 0 || part == ".")
                continue;
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    private static string ToWindowsPath(string p, string? home)
    {
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
        {
            home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            p = home + (p.Length > 1 ? p[1..] : "");
        }
        else if (TryDriveFromUnix(p, "/mnt/", out var wsl))
        {
            p = wsl;
        }
        else if (TryDriveFromUnix(p, "/", out var gitBash))
        {
            p = gitBash;
        }
        return p.Replace('/', '\\');
    }

    // "/c/Users/x" (Git Bash, MSYS, Cygwin without /cygdrive) or "/mnt/c/x" (WSL) -> "C:\Users\x".
    private static bool TryDriveFromUnix(string p, string prefix, out string result)
    {
        result = p;
        int i = prefix.Length;
        if (p.Length < i + 1 || !p.StartsWith(prefix, StringComparison.Ordinal) || !char.IsAsciiLetter(p[i]))
            return false;
        if (p.Length > i + 1 && p[i + 1] != '/')
            return false;
        result = char.ToUpperInvariant(p[i]) + ":\\" + (p.Length > i + 2 ? p[(i + 2)..] : "");
        return true;
    }

    private static string Normalize(string full)
    {
        // Keep "C:\" but drop a trailing separator elsewhere.
        if (full.Length > 3 && (full.EndsWith('\\') || full.EndsWith('/')))
            full = full.TrimEnd('\\', '/');
        return full;
    }

    /// <summary>
    /// Resolves and checks a match. <paramref name="fileExists"/> / <paramref name="directoryExists"/>
    /// are injectable for tests (default: <see cref="File.Exists"/> / <see cref="Directory.Exists"/>).
    /// </summary>
    public static FileLinkTarget? ResolveTarget(FilePathMatch match, string? workingDirectory,
        Func<string, bool>? fileExists = null, Func<string, bool>? directoryExists = null, string? homeDirectory = null,
        Platform.OsKind? os = null)
    {
        var full = Resolve(match.Path, workingDirectory, homeDirectory, os);
        if (full == null)
            return null;
        fileExists ??= File.Exists;
        directoryExists ??= Directory.Exists;
        bool isFile = SafeCheck(fileExists, full);
        bool isDir = !isFile && SafeCheck(directoryExists, full);
        return new FileLinkTarget(full, match.Line, match.Column, isFile || isDir, isDir);
    }

    private static bool SafeCheck(Func<string, bool> check, string path)
    {
        try { return check(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
