using System.Text;

namespace ShepherdTerm.Core.Services;

/// <summary>A complete answer file, read and ready to handle.</summary>
public sealed record TeamsAnswerFile(string Path, string Content, DateTimeOffset LastWriteUtc);

/// <summary>Where a handled file goes: processed/ or rejected/ (with a reason file).</summary>
public sealed record TeamsAnswerFileResult(bool Rejected, string Reason);

/// <summary>
/// Watches the OneDrive-synced answers folder. OneDrive writes files in stages (placeholder, temp
/// name, growing size) and FileSystemWatcher drops events, so the watcher is only a hint: a
/// periodic rescan is the source of truth. A file is handled once it is complete: not a temp/
/// placeholder name, non-empty, size and timestamp unchanged for <see cref="StableFor"/>, and
/// openable without a sharing violation. Handled files move to processed/ or rejected/ (each
/// capped at <see cref="KeepFiles"/>). Never throws from scans.
/// </summary>
public sealed class TeamsAnswerWatcher : IDisposable
{
    public const string ProcessedFolderName = "processed";
    public const string RejectedFolderName = "rejected";
    public const string ReasonSuffix = ".reason.txt";
    public const long MaxFileBytes = 256 * 1024;
    public static readonly TimeSpan EmptyFileTimeout = TimeSpan.FromMinutes(2);

    private readonly string _folder;
    private readonly Func<TeamsAnswerFile, Task<TeamsAnswerFileResult>> _handler;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TeamsAskLog? _log;
    private readonly Dictionary<string, Observation> _observations = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private Timer? _debounce;
    private volatile bool _rescanRequested;
    private bool _disposed;

    private sealed record Observation(long Size, DateTime LastWriteUtc, DateTimeOffset StableSince);

    public TeamsAnswerWatcher(
        string folder,
        Func<TeamsAnswerFile, Task<TeamsAnswerFileResult>> handler,
        Func<DateTimeOffset>? utcNow = null,
        TeamsAskLog? log = null)
    {
        _folder = folder;
        _handler = handler;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public string Folder => _folder;
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromSeconds(5);
    public int KeepFiles { get; init; } = 200;

    /// <summary>OneDrive/Office temp and placeholder names that must never be read.</summary>
    public static bool IsTemporaryName(string fileName) =>
        fileName.StartsWith("~$", StringComparison.Ordinal)
        || fileName.StartsWith(".~", StringComparison.Ordinal)
        || fileName.StartsWith('.')
        || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(ReasonSuffix, StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts the FileSystemWatcher (best effort) and the periodic rescan.</summary>
    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TeamsAnswerWatcher));
        try { Directory.CreateDirectory(_folder); } catch { }

        try
        {
            _watcher = new FileSystemWatcher(_folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            _watcher.Created += (_, _) => ScheduleScan();
            _watcher.Changed += (_, _) => ScheduleScan();
            _watcher.Renamed += (_, _) => ScheduleScan();
            _watcher.Error += (_, _) => ScheduleScan();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            // The rescan timer still works without it (e.g. folder not there yet).
            _log?.Write($"WATCHER unavailable ({ex.GetType().Name}); relying on rescan");
            _watcher?.Dispose();
            _watcher = null;
        }

        _timer = new Timer(_ => _ = ScanOnceAsync(), null, TimeSpan.Zero, RescanInterval);
    }

    private void ScheduleScan()
    {
        if (_disposed) return;
        // Wait just past the stability window so a single event can complete a file.
        var due = StableFor + TimeSpan.FromMilliseconds(200);
        try
        {
            if (_debounce == null)
                _debounce = new Timer(_ => _ = ScanOnceAsync(), null, due, Timeout.InfiniteTimeSpan);
            else
                _debounce.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>One pass over the answers folder. Returns how many files were handled.</summary>
    public async Task<int> ScanOnceAsync()
    {
        if (_disposed)
            return 0;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            _rescanRequested = true;
            return 0;
        }

        var handled = 0;
        try
        {
            do
            {
                _rescanRequested = false;
                handled += await ScanCoreAsync().ConfigureAwait(false);
            }
            while (_rescanRequested && !_disposed);
        }
        catch (Exception ex)
        {
            _log?.Write($"SCAN error ({ex.GetType().Name})");
        }
        finally
        {
            _gate.Release();
        }
        return handled;
    }

    private async Task<int> ScanCoreAsync()
    {
        if (!Directory.Exists(_folder))
            return 0;

        var now = _utcNow();
        var handled = 0;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in Directory.EnumerateFiles(_folder).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (IsTemporaryName(name))
                continue;
            present.Add(path);

            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) continue;
            }
            catch
            {
                continue;
            }

            if (!_observations.TryGetValue(path, out var seen)
                || seen.Size != info.Length
                || seen.LastWriteUtc != info.LastWriteTimeUtc)
            {
                _observations[path] = new Observation(info.Length, info.LastWriteTimeUtc, now);
                continue;
            }

            if (now - seen.StableSince < StableFor)
                continue;

            if (info.Length == 0)
            {
                if (now - seen.StableSince >= EmptyFileTimeout)
                {
                    Move(path, rejected: true, "empty file");
                    _observations.Remove(path);
                    handled++;
                }
                continue;
            }

            if (info.Length > MaxFileBytes)
            {
                Move(path, rejected: true, $"file too large ({info.Length} bytes)");
                _observations.Remove(path);
                handled++;
                continue;
            }

            string? content = TryReadExclusive(path);
            if (content == null)
                continue; // still being written / synced; try again next scan

            TeamsAnswerFileResult result;
            try
            {
                result = await _handler(new TeamsAnswerFile(path, content, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero))).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new TeamsAnswerFileResult(true, $"handler error ({ex.GetType().Name})");
            }

            Move(path, result.Rejected, result.Reason);
            _observations.Remove(path);
            handled++;
        }

        foreach (var stale in _observations.Keys.Where(k => !present.Contains(k)).ToList())
            _observations.Remove(stale);

        return handled;
    }

    /// <summary>Reads the file only if no one else has it open for writing (OneDrive mid-sync).</summary>
    private static string? TryReadExclusive(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Move(string path, bool rejected, string reason)
    {
        var targetDir = Path.Combine(_folder, rejected ? RejectedFolderName : ProcessedFolderName);
        try
        {
            Directory.CreateDirectory(targetDir);
            var target = UniquePath(targetDir, Path.GetFileName(path));
            File.Move(path, target);
            // Prune by handling order, not by whatever timestamp the sync gave the file.
            try { File.SetLastWriteTimeUtc(target, DateTime.UtcNow); } catch { }
            if (rejected)
                File.WriteAllText(target + ReasonSuffix, reason + Environment.NewLine);
            Prune(targetDir);
        }
        catch (Exception ex)
        {
            _log?.Write($"MOVE failed ({ex.GetType().Name}) file={ShortName(path)}");
            // Couldn't move it: delete so it isn't handled again (dedupe would also catch it).
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>Answer files are named after the question id (a capability): log a prefix only.</summary>
    private static string ShortName(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length <= 6 ? name : name[..6] + "…";
    }

    private static string UniquePath(string dir, string fileName)
    {
        var target = Path.Combine(dir, fileName);
        if (!File.Exists(target))
            return target;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; ; i++)
        {
            target = Path.Combine(dir, $"{stem}-{i}{ext}");
            if (!File.Exists(target))
                return target;
        }
    }

    /// <summary>Keeps the newest <see cref="KeepFiles"/> files (reason files go with their message file).</summary>
    private void Prune(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles()
                .Where(f => !f.Name.EndsWith(ReasonSuffix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var old in files.Skip(KeepFiles))
            {
                try { old.Delete(); } catch { }
                try { File.Delete(old.FullName + ReasonSuffix); } catch { }
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _watcher?.Dispose(); } catch { }
        try { _timer?.Dispose(); } catch { }
        try { _debounce?.Dispose(); } catch { }
    }
}
