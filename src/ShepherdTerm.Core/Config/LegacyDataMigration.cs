namespace ShepherdTerm.Core.Config;

public enum LegacyMigrationOutcome { NothingToDo, Migrated, Failed }

/// <summary>What <see cref="LegacyDataMigration.Migrate"/> did.</summary>
public sealed record LegacyMigrationResult(LegacyMigrationOutcome Outcome, int FilesCopied, IReadOnlyList<string> Errors, string? Message = null)
{
    public static LegacyMigrationResult NothingToDo { get; } = new(LegacyMigrationOutcome.NothingToDo, 0, []);

    public static LegacyMigrationResult Failed(string message) => new(LegacyMigrationOutcome.Failed, 0, [], message);
}

/// <summary>
/// Shepherd Term was called cmux: its data lived in <c>%LOCALAPPDATA%\cmux</c> (settings, session and
/// restore state, layout presets, snippets, Teams state, the webhook <c>cmux.env</c>, …). On the first
/// run after the rename the new folder doesn't exist yet; then the old folder is <b>copied</b> into
/// it. The old folder is never moved, changed or deleted: it stays as a backup, and an old cmux that
/// is still installed keeps working with it.
/// <para>
/// Copied: everything except the <c>logs</c> folder and <c>*.log</c> files at the top (transcripts
/// and debug logs can be large and are history, not state). <c>cmux.env</c> is copied as
/// <c>sterm.env</c> (its <c>CMUX_TEAMS_WEBHOOK_URL</c> key is still read). The copy goes to a staging
/// folder next to the new one and is renamed into place at the end, so a process that starts at
/// the same moment never sees a half-copied folder, and two processes migrating at once can't both
/// win. Files that can't be read are skipped and listed in the marker file.
/// </para>
/// </summary>
public static class LegacyDataMigration
{
    /// <summary>Written into the new folder: where the data came from, when, and what was skipped.</summary>
    public const string MarkerFileName = "migrated-from-cmux.txt";
    public const string LegacyEnvFileName = "cmux.env";
    public const string EnvFileName = "sterm.env";

    private static readonly string[] SkippedTopLevelDirectories = ["logs"];

    /// <summary>
    /// Copies <paramref name="legacyHome"/> to <paramref name="newHome"/> if the new folder doesn't
    /// exist and the old one does; otherwise does nothing. Never throws.
    /// </summary>
    public static LegacyMigrationResult Migrate(string legacyHome, string newHome, Func<DateTimeOffset>? clock = null)
    {
        string? staging = null;
        try
        {
            var source = Path.GetFullPath(legacyHome);
            var target = Path.GetFullPath(newHome);
            if (Directory.Exists(target) || !Directory.Exists(source)
                || string.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(target), StringComparison.OrdinalIgnoreCase))
                return LegacyMigrationResult.NothingToDo;

            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(target))!;
            Directory.CreateDirectory(parent);
            staging = Path.Combine(parent, $".{Path.GetFileName(Path.TrimEndingDirectorySeparator(target))}.migrating-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);

            var errors = new List<string>();
            var copied = CopyTree(source, staging, topLevel: true, errors);

            var now = (clock ?? (() => DateTimeOffset.Now))();
            var marker = new List<string>
            {
                $"Copied from {source} on {now:yyyy-MM-dd HH:mm:ss zzz} by Shepherd Term (formerly cmux).",
                $"{copied} file(s) copied. The old folder was left unchanged as a backup; delete it once you no longer need it.",
                "Not copied: the logs folder and top-level *.log files.",
            };
            if (errors.Count > 0)
            {
                marker.Add("Could not copy:");
                marker.AddRange(errors.Select(e => "  " + e));
            }
            File.WriteAllLines(Path.Combine(staging, MarkerFileName), marker);

            try
            {
                Directory.Move(staging, target);
            }
            catch (IOException) when (Directory.Exists(target))
            {
                // Another process (app, daemon or a hook's CLI) migrated first: keep its copy.
                TryDelete(staging);
                return LegacyMigrationResult.NothingToDo;
            }
            staging = null;
            return new LegacyMigrationResult(LegacyMigrationOutcome.Migrated, copied, errors,
                $"Copied {copied} file(s) from {source} to {target}.");
        }
        catch (Exception ex)
        {
            if (staging != null)
                TryDelete(staging);
            return LegacyMigrationResult.Failed(ex.Message);
        }
    }

    private static int CopyTree(string sourceDir, string targetDir, bool topLevel, List<string> errors)
    {
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (topLevel && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                continue;
            var targetName = topLevel && string.Equals(name, LegacyEnvFileName, StringComparison.OrdinalIgnoreCase) ? EnvFileName : name;
            try
            {
                CopyShared(file, Path.Combine(targetDir, targetName));
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetRelativePath(sourceDir, file)}: {ex.Message}");
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (topLevel && SkippedTopLevelDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;
            // Junctions/symlinks could point anywhere (or back up the tree): don't follow them.
            if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            var sub = Path.Combine(targetDir, name);
            Directory.CreateDirectory(sub);
            copied += CopyTree(dir, sub, topLevel: false, errors);
        }
        return copied;
    }

    /// <summary>Copies a file that a running cmux may have open (it writes with FileShare.Read at most).</summary>
    private static void CopyShared(string source, string target)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            input.CopyTo(output);
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
