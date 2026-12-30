using System.Text;

namespace ShepherdTerm.Core.Services.Integration;

/// <summary>Outcome of an installer action (install, remove, bell option).</summary>
/// <param name="Success">False = refused or failed; nothing was written.</param>
/// <param name="Changed">The file was written (false for "already installed" / "nothing to remove").</param>
/// <param name="Message">One line for the user (Settings status line, CLI output).</param>
/// <param name="BackupPath">The copy of the previous file, when one was made.</param>
public sealed record IntegrationResult(bool Success, bool Changed, string Message, string? BackupPath = null)
{
    public static IntegrationResult Failed(string message) => new(false, false, message);
    public static IntegrationResult Unchanged(string message) => new(true, false, message);
}

/// <summary>
/// Writes another program's config file (Claude Code settings.json, Codex config.toml) without ever
/// leaving it broken: a timestamped backup of the old file first, then the new content goes to a
/// temp file in the same folder and replaces the original in one move.
/// </summary>
public static class IntegrationFile
{
    /// <summary>Backup suffix: <c>settings.json.sterm-bak-20261229-120000</c>.</summary>
    public const string BackupMarker = ".sterm-bak-";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Reads the file (null when it doesn't exist).</summary>
    public static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// Backs up <paramref name="path"/> (if it exists) and replaces it atomically with
    /// <paramref name="content"/>. Returns the backup path (null when there was no file).
    /// </summary>
    public static string? WriteWithBackup(string path, string content, DateTime now)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);

        string? backup = null;
        if (File.Exists(full))
        {
            backup = $"{full}{BackupMarker}{now:yyyyMMdd-HHmmss}";
            for (var i = 2; File.Exists(backup); i++)
                backup = $"{full}{BackupMarker}{now:yyyyMMdd-HHmmss}-{i}";
            File.Copy(full, backup);
        }

        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.sterm-tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(temp, content, Utf8NoBom);
            // Same folder, so this is a rename: readers see the old file or the new one, never half of it.
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException) { /* best effort */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
        return backup;
    }

    /// <summary>The hook / notify path form: forward slashes (works from cmd, PowerShell and Git Bash alike).</summary>
    public static string NormalizeExePath(string path) => path.Trim().Trim('"').Replace('\\', '/');

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(NormalizeExePath(a), NormalizeExePath(b), StringComparison.OrdinalIgnoreCase);
}
