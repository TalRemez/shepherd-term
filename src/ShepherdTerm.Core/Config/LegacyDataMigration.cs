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
/// run after the rename the old folder is <b>copied</b> into the new one. The old folder is never
/// moved, changed or deleted: it stays as a backup, and an old cmux that is still installed keeps
/// working with it.
/// <para>
/// "First run" means the new folder has no <see cref="MarkerFileName"/> and none of the
/// <see cref="UserStateItems"/>. A new folder that holds only logs or debug output (a
/// <c>daemon-debug.log</c>, <c>logs\</c>, an <c>agent\</c> folder written by an early start or a
/// test run) still counts as empty: checking only "does the folder exist" once skipped a real
/// user's migration because a test run had written a debug log there. A folder with real user data
/// is never migrated over.
/// </para>
/// <para>
/// Copied: everything except the <c>logs</c> folder and <c>*.log</c> files at the top (transcripts
/// and debug logs can be large and are history, not state). <c>cmux.env</c> is copied as
/// <c>sterm.env</c> (its <c>CMUX_TEAMS_WEBHOOK_URL</c> key is still read). The copy goes to a staging
/// folder next to the new one. If the new folder doesn't exist, the staging folder is renamed into
/// place, so a process that starts at the same moment never sees a half-copied folder, and two
/// processes migrating at once can't both win. If it exists (logs only), the staged items are moved
/// in one by one (renames on the same volume) without replacing anything already there; the
/// <see cref="UserStateItems"/> go last and the marker after them, so another process keeps seeing
/// "not migrated" until the data is in. Files that can't be read are skipped and listed in the
/// marker file.
/// </para>
/// </summary>
public static class LegacyDataMigration
{
    /// <summary>Written into the new folder: where the data came from, when, and what was skipped.</summary>
    public const string MarkerFileName = "migrated-from-cmux.txt";
    public const string LegacyEnvFileName = "cmux.env";
    public const string EnvFileName = "sterm.env";

    /// <summary>
    /// Top-level items whose presence in the new folder means it holds real user data: it is then
    /// never migrated into. Anything else there (logs, debug output) doesn't count.
    /// </summary>
    public static IReadOnlyList<string> UserStateItems { get; } = ["settings.json", "session.json", "layouts", "pane-agents.json"];

    private static readonly string[] SkippedTopLevelDirectories = ["logs"];

    /// <summary>
    /// True when <paramref name="newHome"/> may receive the cmux data: it doesn't exist, or it has
    /// neither the migration marker nor any of the <see cref="UserStateItems"/>.
    /// </summary>
    public static bool NeedsMigration(string newHome) =>
        !Directory.Exists(newHome)
        || (!Path.Exists(Path.Combine(newHome, MarkerFileName))
            && !UserStateItems.Any(item => Path.Exists(Path.Combine(newHome, item))));

    /// <summary>
    /// Copies <paramref name="legacyHome"/> into <paramref name="newHome"/> if the old folder exists
    /// and the new one holds neither migrated nor real user data (<see cref="NeedsMigration"/>);
    /// otherwise does nothing. Never throws.
    /// </summary>
    public static LegacyMigrationResult Migrate(string legacyHome, string newHome, Func<DateTimeOffset>? clock = null)
    {
        string? staging = null;
        try
        {
            var source = Path.GetFullPath(legacyHome);
            var target = Path.GetFullPath(newHome);
            if (!NeedsMigration(target) || !Directory.Exists(source)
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
            if (!Directory.Exists(target))
            {
                File.WriteAllLines(Path.Combine(staging, MarkerFileName), marker);
                try
                {
                    Directory.Move(staging, target);
                    return Migrated(copied, errors, source, target);
                }
                catch (IOException) when (Directory.Exists(target))
                {
                    // Another process created the folder meanwhile. If it migrated (or the app
                    // already saved real state), keep that; if it only wrote a log, merge below.
                    if (!NeedsMigration(target))
                    {
                        TryDelete(staging);
                        staging = null;
                        return LegacyMigrationResult.NothingToDo;
                    }
                    File.Delete(Path.Combine(staging, MarkerFileName));
                }
            }

            // The new folder exists but holds only logs or debug output: move the staged items in
            // without replacing anything there, the user-state items last, then the marker.
            var kept = new List<string>();
            var entries = Directory.EnumerateFileSystemEntries(staging)
                .OrderBy(path => UserStateItems.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) ? 1 : 0)
                .ToList();
            foreach (var entry in entries)
                MoveInto(entry, Path.Combine(target, Path.GetFileName(entry)), target, kept);
            if (kept.Count > 0)
            {
                marker.Add("Already in the new folder, kept as they were (not copied over):");
                marker.AddRange(kept.Select(k => "  " + k));
            }
            WriteMarker(Path.Combine(target, MarkerFileName), marker);
            TryDelete(staging);
            staging = null;
            return Migrated(copied, errors, source, target);
        }
        catch (Exception ex)
        {
            if (staging != null)
                TryDelete(staging);
            return LegacyMigrationResult.Failed(ex.Message);
        }
    }

    private static LegacyMigrationResult Migrated(int copied, List<string> errors, string source, string target) =>
        new(LegacyMigrationOutcome.Migrated, copied, errors, $"Copied {copied} file(s) from {source} to {target}.");

    /// <summary>
    /// Moves a staged file or folder to <paramref name="destination"/>. Never replaces an existing
    /// file (it is listed in <paramref name="kept"/> instead); merges into an existing folder.
    /// </summary>
    private static void MoveInto(string staged, string destination, string root, List<string> kept)
    {
        if (Directory.Exists(staged))
        {
            if (!Path.Exists(destination))
            {
                try
                {
                    Directory.Move(staged, destination);
                    return;
                }
                catch (IOException) when (Path.Exists(destination))
                {
                    // Created meanwhile: merge below.
                }
            }
            if (!Directory.Exists(destination))
            {
                kept.Add(Path.GetRelativePath(root, destination));
                return;
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(staged))
                MoveInto(entry, Path.Combine(destination, Path.GetFileName(entry)), root, kept);
            return;
        }

        if (Path.Exists(destination))
        {
            kept.Add(Path.GetRelativePath(root, destination));
            return;
        }
        try
        {
            File.Move(staged, destination, overwrite: false);
        }
        catch (IOException) when (Path.Exists(destination))
        {
            kept.Add(Path.GetRelativePath(root, destination));
        }
    }

    private static void WriteMarker(string path, List<string> lines)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            foreach (var line in lines)
                writer.WriteLine(line);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process finished the same merge first; it copied the same data.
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
