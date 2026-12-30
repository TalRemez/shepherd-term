using System.Text.Json;
using System.Text.RegularExpressions;
using Cmux.Core.Config;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>
/// Tracks shell commands via OSC 133 prompt markers and maintains a searchable log.
/// Completed commands are persisted to daily JSONL files under %LOCALAPPDATA%/cmux/logs
/// (or a caller-supplied directory).
/// </summary>
public class CommandLogService : IDisposable
{
    private const int MaxEntries = 5000;

    /// <summary>
    /// Default per-day log file cap. When an append pushes a daily file past this size the file
    /// is compacted to its newest entries (about half the cap) so a runaway day cannot grow forever.
    /// </summary>
    public const long DefaultMaxLogFileBytes = 16L * 1024 * 1024;

    private static readonly string DefaultLogsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "logs");

    private readonly string LogsDir;
    private readonly long _maxLogFileBytes;
    private readonly Action _settingsChangedHandler;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly List<CommandLogEntry> _log = [];
    private readonly object _lock = new();

    /// <summary>
    /// The currently active (unfinished) command per pane.
    /// </summary>
    private readonly Dictionary<string, CommandLogEntry> _activeCommands = [];

    private DateOnly? _lastRetentionSweepDate;
    private DateOnly? _lastTranscriptRetentionSweepDate;

    private static readonly Regex SecretEnvAssignmentRegex = new(
        @"(\b[A-Za-z0-9_]*(?:PASSWORD|PASSWD|TOKEN|SECRET|API_KEY|ACCESS_KEY)[A-Za-z0-9_]*\s*=\s*)(\""[^\""\r\n]*\""|'[^'\r\n]*'|[^\s\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The flag must start a word (start of text, whitespace or an opening quote), otherwise file
    // names such as "my-secret notes.txt" would be treated as the flag "-secret".
    private static readonly Regex SecretFlagRegex = new(
        @"((?<=^|[\s""'(])(?:\-\-(?:password|passwd|pwd|token|secret|client[-_]?secret|api[-_]?key|access[-_]?key|auth[-_]?token)|\-(?:password|passwd|pwd|token|secret))(?:\s+|=))(\""[^\""\r\n]*\""|'[^'\r\n]*'|[^\s\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Well-known credential formats that are unambiguous wherever they appear in a command line.
    private static readonly Regex KnownTokenRegex = new(
        @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_\-]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}|sk-(?:proj-|ant-)?[A-Za-z0-9_\-]{20,}|(?:AKIA|ASIA)[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{35}|npm_[A-Za-z0-9]{36}|eyJ[A-Za-z0-9_\-]{5,}\.eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]+)",
        RegexOptions.Compiled);

    private static readonly Regex BearerRegex = new(
        @"(\b(?:bearer|basic)\s+)([A-Za-z0-9._~+/\-]{8,}=*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A whole command that is just an environment assignment: NAME=value or $env:NAME=value.
    private static readonly Regex BareEnvAssignmentRegex = new(
        @"^((?:\$env:)?[A-Za-z_][A-Za-z0-9_]*\s*=\s*)(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Executable / cmdlet-like names: Get-Process, docker-compose, python3.11, pip3.12, 7z, x86_64-gcc.
    private static readonly Regex CommandNameRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9_]*(?:[\-.+][A-Za-z0-9_]+)*$",
        RegexOptions.Compiled);

    // A lone PowerShell variable reference such as $PSVersionTable or $env:PATH.
    private static readonly Regex VariableReferenceRegex = new(
        @"^\$(?:env:)?[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UriCredentialsRegex = new(
        @"([a-z][a-z0-9+\-.]*://[^\s/@:]+:)([^@\s]+)(@)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IReadOnlyList<CommandLogEntry> Log
    {
        get
        {
            lock (_lock)
                return _log.ToList().AsReadOnly();
        }
    }

    public event Action? LogChanged;

    public CommandLogService() : this(DefaultLogsDir)
    {
    }

    /// <summary>
    /// Creates a service that stores its JSONL logs (and the <c>terminal</c> transcript folder)
    /// under <paramref name="logsDirectory"/> instead of %LOCALAPPDATA%\cmux\logs.
    /// </summary>
    public CommandLogService(string logsDirectory, long maxLogFileBytes = DefaultMaxLogFileBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        LogsDir = logsDirectory;
        _maxLogFileBytes = Math.Max(1024, maxLogFileBytes);

        ApplyRetentionPolicy();
        ApplyTranscriptRetentionPolicy();
        ScrubSensitiveDataInLogFiles();
        ScrubSensitiveDataInTranscriptFiles();
        LoadRecentFromDisk(days: GetLoadWindowDays());

        _settingsChangedHandler = () =>
        {
            ApplyRetentionPolicy();
            ApplyTranscriptRetentionPolicy();
        };
        SettingsService.SettingsChanged += _settingsChangedHandler;
    }

    /// <summary>Unsubscribes from settings change notifications.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_settingsChangedHandler != null)
            SettingsService.SettingsChanged -= _settingsChangedHandler;
        GC.SuppressFinalize(this);
    }

    public string GetLogsDirectoryPath()
    {
        Directory.CreateDirectory(LogsDir);
        return LogsDir;
    }

    public string GetTerminalTranscriptsDirectoryPath()
    {
        var dir = Path.Combine(GetLogsDirectoryPath(), "terminal");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string? SaveTerminalTranscript(string workspaceId, string surfaceId, string paneId, string? workingDirectory, string? text, string reason)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            MaybeApplyTranscriptRetentionPolicy();

            var sanitizedText = SanitizeTranscriptText(text);
            if (string.IsNullOrWhiteSpace(sanitizedText))
                return null;

            var root = GetTerminalTranscriptsDirectoryPath();
            var dayDir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(dayDir);

            var ts = DateTime.Now;
            var safeReason = SanitizeFileNameSegment(reason);
            var fileName = $"{ts:HHmmss}_{safeReason}_{ShortId(workspaceId)}_{ShortId(surfaceId)}_{ShortId(paneId)}.log";
            var filePath = Path.Combine(dayDir, fileName);
            for (int n = 2; File.Exists(filePath) && n < 1000; n++)
                filePath = Path.Combine(dayDir, $"{Path.GetFileNameWithoutExtension(fileName)}_{n}.log");

            var header = string.Join(Environment.NewLine,
                "# cmux terminal transcript",
                $"# captured-at: {ts:O}",
                $"# workspace-id: {workspaceId}",
                $"# surface-id: {surfaceId}",
                $"# pane-id: {paneId}",
                $"# reason: {reason}",
                $"# working-directory: {(string.IsNullOrWhiteSpace(workingDirectory) ? "-" : workingDirectory)}",
                "");

            File.WriteAllText(filePath, header + Environment.NewLine + sanitizedText);
            return filePath;
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<TerminalTranscriptEntry> GetTerminalTranscripts(int maxEntries = 2000)
    {
        try
        {
            MaybeApplyTranscriptRetentionPolicy();
            var root = GetTerminalTranscriptsDirectoryPath();
            var files = Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories)
                .Select(path => ParseTranscriptMetadata(path))
                .Where(entry => entry != null)
                .Cast<TerminalTranscriptEntry>()
                .OrderByDescending(entry => entry.CapturedAt)
                .Take(Math.Max(1, maxEntries))
                .ToList();

            return files.AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public string LoadTerminalTranscriptContent(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return string.Empty;

        try
        {
            var lines = File.ReadAllLines(filePath);
            int startIndex = 0;

            while (startIndex < lines.Length && lines[startIndex].StartsWith("#", StringComparison.Ordinal))
                startIndex++;

            while (startIndex < lines.Length && string.IsNullOrWhiteSpace(lines[startIndex]))
                startIndex++;

            var content = string.Join(Environment.NewLine, lines.Skip(startIndex));
            return SanitizeTranscriptText(content);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void ScrubSensitiveDataInTranscriptFiles()
    {
        try
        {
            var root = GetTerminalTranscriptsDirectoryPath();
            foreach (var filePath in Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories))
            {
                var original = File.ReadAllText(filePath);
                var sanitized = SanitizeTranscriptText(original);

                if (!string.Equals(original, sanitized, StringComparison.Ordinal))
                    WriteAllTextAtomic(filePath, sanitized);
            }
        }
        catch
        {
            // Best effort scrub.
        }
    }

    public void ScrubSensitiveDataInLogFiles()
    {
        // Appends happen under _lock; rewriting a file concurrently would lose them.
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
            }
            catch
            {
                return;
            }

            foreach (var filePath in SafeEnumerate(LogsDir, "*.jsonl"))
            {
                try
                {
                    ScrubLogFile(filePath);
                }
                catch
                {
                    // Best effort per file: one locked/unreadable file must not stop the rest.
                }
            }
        }
    }

    private void ScrubLogFile(string filePath)
    {
        bool changed = false;
        var cleaned = new List<string>();

        foreach (var line in File.ReadLines(filePath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                var entry = JsonSerializer.Deserialize<CommandLogEntry>(line, JsonOptions);
                if (entry == null)
                {
                    changed = true;
                    continue;
                }

                var original = entry.Command;
                entry.Command = SanitizeCommandForStorage(entry.Command);

                if (string.IsNullOrWhiteSpace(entry.Command))
                {
                    changed = true;
                    continue;
                }

                if (!string.Equals(original, entry.Command, StringComparison.Ordinal))
                    changed = true;

                cleaned.Add(JsonSerializer.Serialize(entry, JsonOptions));
            }
            catch
            {
                changed = true;
            }
        }

        if (changed)
            WriteAllLinesAtomic(filePath, cleaned);
    }

    public void ApplyRetentionPolicy()
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(LogsDir);

                var days = GetRetentionDaysOrNull();
                if (days is null)
                {
                    _lastRetentionSweepDate = DateOnly.FromDateTime(DateTime.Today);
                    return;
                }

                var cutoff = DateOnly.FromDateTime(DateTime.Today.AddDays(-(days.Value - 1)));

                foreach (var filePath in Directory.EnumerateFiles(LogsDir, "*.jsonl"))
                {
                    var fileName = Path.GetFileNameWithoutExtension(filePath);
                    if (!TryParseLogFileDate(fileName, out var date))
                        continue;

                    if (date < cutoff)
                        TryDelete(filePath);
                }

                _log.RemoveAll(e => DateOnly.FromDateTime(e.StartedAt.ToLocalTime()) < cutoff);
                _lastRetentionSweepDate = DateOnly.FromDateTime(DateTime.Today);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    public void ApplyTranscriptRetentionPolicy()
    {
        try
        {
            var days = GetTranscriptRetentionDaysOrNull();
            if (days is null)
            {
                _lastTranscriptRetentionSweepDate = DateOnly.FromDateTime(DateTime.Today);
                return;
            }

            var root = GetTerminalTranscriptsDirectoryPath();
            var cutoffDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-(days.Value - 1)));

            foreach (var filePath in Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories))
            {
                var fileDate = DateOnly.FromDateTime(File.GetLastWriteTime(filePath));
                if (fileDate < cutoffDate)
                    TryDelete(filePath);
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }

            _lastTranscriptRetentionSweepDate = DateOnly.FromDateTime(DateTime.Today);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    public IReadOnlyList<DateOnly> GetAvailableDates()
    {
        MaybeApplyRetentionPolicy();

        try
        {
            Directory.CreateDirectory(LogsDir);

            var dates = Directory.EnumerateFiles(LogsDir, "*.jsonl")
                .Select(Path.GetFileNameWithoutExtension)
                .Select(name => TryParseLogFileDate(name, out var d) ? d : (DateOnly?)null)
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .Distinct()
                .OrderByDescending(d => d)
                .ToList();

            return dates.AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<CommandLogEntry> GetForDate(DateOnly date)
    {
        MaybeApplyRetentionPolicy();

        var entriesById = new Dictionary<string, CommandLogEntry>(StringComparer.Ordinal);
        var filePath = Path.Combine(GetLogsDirectoryPath(), $"{date:yyyy-MM-dd}.jsonl");

        foreach (var line in ReadLinesShared(filePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<CommandLogEntry>(line, JsonOptions);
                if (entry == null || string.IsNullOrEmpty(entry.Id))
                    continue;

                entry.Command = SanitizeCommandForStorage(entry.Command);
                if (string.IsNullOrWhiteSpace(entry.Command))
                    continue;

                entriesById[entry.Id] = entry;
            }
            catch
            {
                // Ignore malformed lines
            }
        }

        lock (_lock)
        {
            foreach (var entry in _log.Where(e => DateOnly.FromDateTime(e.StartedAt.ToLocalTime()) == date))
                entriesById[entry.Id] = entry;
        }

        return entriesById.Values
            .OrderByDescending(e => e.StartedAt)
            .ToList()
            .AsReadOnly();
    }

    public string? SanitizeCommandForStorage(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var sanitized = command.Trim();

        // A whole command that is a single env assignment with no spaces ("$env:X='y'",
        // "FOO=bar"): keep the variable name, redact the value.
        if (!sanitized.Any(char.IsWhiteSpace))
        {
            var bare = BareEnvAssignmentRegex.Match(sanitized);
            if (bare.Success)
                return Truncate(bare.Groups[1].Value + "[REDACTED]");
        }

        // Safety net for manual fallback: password prompts often produce a lone token.
        if (LooksLikeSecretInput(sanitized))
            return null;

        return Truncate(RedactSecrets(sanitized));
    }

    private static string Truncate(string value) => value.Length > 4096 ? value[..4096] : value;

    internal static string RedactSecrets(string text)
    {
        var sanitized = SecretEnvAssignmentRegex.Replace(text, "$1[REDACTED]");
        sanitized = SecretFlagRegex.Replace(sanitized, "$1[REDACTED]");
        sanitized = UriCredentialsRegex.Replace(sanitized, "$1[REDACTED]$3");
        sanitized = BearerRegex.Replace(sanitized, "$1[REDACTED]");
        sanitized = KnownTokenRegex.Replace(sanitized, "[REDACTED]");
        return sanitized;
    }

    public void RecordManualCommandSubmission(string paneId, string workspaceId, string surfaceId, string command, string? workingDirectory)
    {
        var trimmed = SanitizeCommandForStorage(command);
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        lock (_lock)
        {
            if (_activeCommands.TryGetValue(paneId, out var existingActive))
            {
                if (string.Equals(existingActive.Command, trimmed, StringComparison.Ordinal))
                    return;

                CompleteActiveCommand(paneId, exitCode: null);
            }

            var entry = new CommandLogEntry
            {
                PaneId = paneId,
                SurfaceId = surfaceId,
                WorkspaceId = workspaceId,
                Command = trimmed,
                WorkingDirectory = workingDirectory,
            };

            _log.Insert(0, entry);
            _activeCommands[paneId] = entry;
            TrimLog();
        }

        LogChanged?.Invoke();
    }

    /// <summary>
    /// Handles an OSC 133 prompt marker.
    /// </summary>
    /// <param name="paneId">The pane that emitted the marker.</param>
    /// <param name="workspaceId">The workspace the pane belongs to.</param>
    /// <param name="surfaceId">The surface the pane belongs to.</param>
    /// <param name="marker">One of 'A' (prompt start), 'B' (command start), 'C' (output start), 'D' (command finished).</param>
    /// <param name="payload">Optional payload; for 'B' usually command text, for 'D' exit code.</param>
    /// <param name="workingDirectory">Current working directory at time of marker, if known.</param>
    public void HandlePromptMarker(string paneId, string workspaceId, string surfaceId, char marker, string? payload, string? workingDirectory)
    {
        lock (_lock)
        {
            switch (marker)
            {
                case 'A':
                    CompleteActiveCommand(paneId, exitCode: null);
                    break;

                case 'B':
                    var command = SanitizeCommandForStorage(payload);
                    if (string.IsNullOrWhiteSpace(command))
                        break;

                    if (_activeCommands.TryGetValue(paneId, out var existing) &&
                        string.Equals(existing.Command, command, StringComparison.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(existing.WorkingDirectory))
                            existing.WorkingDirectory = workingDirectory;
                        break;
                    }

                    CompleteActiveCommand(paneId, exitCode: null);
                    var entry = new CommandLogEntry
                    {
                        PaneId = paneId,
                        SurfaceId = surfaceId,
                        WorkspaceId = workspaceId,
                        Command = command,
                        WorkingDirectory = workingDirectory,
                    };
                    _log.Insert(0, entry);
                    _activeCommands[paneId] = entry;
                    TrimLog();
                    break;

                case 'C':
                    // Informational — output has started; no state change needed.
                    break;

                case 'D':
                    int? exitCode = ParseExitCode(payload);
                    CompleteActiveCommand(paneId, exitCode);
                    break;
            }
        }

        LogChanged?.Invoke();
    }

    /// <summary>
    /// Searches log entries where Command or WorkingDirectory contains the query (case-insensitive).
    /// </summary>
    public IReadOnlyList<CommandLogEntry> Search(string query)
    {
        lock (_lock)
        {
            return _log.Where(e =>
                (e.Command is not null && e.Command.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (e.WorkingDirectory is not null && e.WorkingDirectory.Contains(query, StringComparison.OrdinalIgnoreCase))
            ).ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// Returns all log entries for the given pane.
    /// </summary>
    public IReadOnlyList<CommandLogEntry> GetForPane(string paneId)
    {
        lock (_lock)
        {
            return _log.Where(e => e.PaneId == paneId).ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// Clears only in-memory log and active command tracking.
    /// Files on disk are left intact.
    /// </summary>
    public void ClearInMemory()
    {
        lock (_lock)
        {
            _log.Clear();
            _activeCommands.Clear();
        }

        LogChanged?.Invoke();
    }

    private void CompleteActiveCommand(string paneId, int? exitCode)
    {
        if (_activeCommands.TryGetValue(paneId, out var active))
        {
            active.CompletedAt = DateTime.UtcNow;
            if (exitCode.HasValue)
                active.ExitCode = exitCode.Value;

            _activeCommands.Remove(paneId);
            PersistCompletedEntry(active);
        }
    }

    private void PersistCompletedEntry(CommandLogEntry entry)
    {
        try
        {
            MaybeApplyRetentionPolicy();

            Directory.CreateDirectory(LogsDir);
            var date = DateOnly.FromDateTime(entry.StartedAt.ToLocalTime());
            var filePath = Path.Combine(LogsDir, $"{date:yyyy-MM-dd}.jsonl");
            var line = JsonSerializer.Serialize(entry, JsonOptions);
            File.AppendAllText(filePath, line + Environment.NewLine);
            CompactLogFileIfTooLarge(filePath);
        }
        catch
        {
            // Best effort persistence
        }
    }

    /// <summary>
    /// Keeps a single daily file from growing without bound: once it exceeds the configured cap,
    /// it is atomically rewritten with only its newest lines (about half the cap).
    /// Caller holds <see cref="_lock"/>.
    /// </summary>
    private void CompactLogFileIfTooLarge(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length <= _maxLogFileBytes)
            return;

        var budget = _maxLogFileBytes / 2;
        var kept = new List<string>();
        long size = 0;
        var lines = File.ReadAllLines(filePath);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;
            long lineBytes = System.Text.Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            if (size + lineBytes > budget && kept.Count > 0)
                break;
            size += lineBytes;
            kept.Add(line);
        }

        kept.Reverse();
        WriteAllLinesAtomic(filePath, kept);
    }

    private void LoadRecentFromDisk(int days)
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            var minDate = DateOnly.FromDateTime(DateTime.Now.AddDays(-Math.Abs(days)));

            var files = Directory.EnumerateFiles(LogsDir, "*.jsonl")
                .Select(path => new { Path = path, Name = Path.GetFileNameWithoutExtension(path) })
                .Select(x => new { x.Path, Date = TryParseLogFileDate(x.Name, out var d) ? d : (DateOnly?)null })
                .Where(x => x.Date.HasValue && x.Date.Value >= minDate)
                .OrderByDescending(x => x.Date)
                .Select(x => x.Path)
                .ToList();

            foreach (var file in files)
            {
                // Files are visited newest day first; once the in-memory cap is reached, older days
                // cannot contribute anything that survives TrimLog, so stop reading.
                if (_log.Count >= MaxEntries)
                    break;

                foreach (var line in ReadLinesShared(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<CommandLogEntry>(line, JsonOptions);
                        if (entry == null)
                            continue;

                        entry.Command = SanitizeCommandForStorage(entry.Command);
                        if (string.IsNullOrWhiteSpace(entry.Command))
                            continue;

                        _log.Add(entry);
                    }
                    catch
                    {
                        // Ignore malformed line
                    }
                }
            }

            _log.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            TrimLog();
        }
        catch
        {
            // Best effort load
        }
    }

    private void TrimLog()
    {
        while (_log.Count > MaxEntries)
            _log.RemoveAt(_log.Count - 1);
    }

    private void MaybeApplyRetentionPolicy()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (_lastRetentionSweepDate == today)
            return;

        ApplyRetentionPolicy();
    }

    private void MaybeApplyTranscriptRetentionPolicy()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (_lastTranscriptRetentionSweepDate == today)
            return;

        ApplyTranscriptRetentionPolicy();
    }

    private static int? GetRetentionDaysOrNull()
    {
        var configured = SettingsService.Current.CommandLogRetentionDays;

        if (configured < 0)
            configured = 90;

        if (configured == 0)
            return null;

        return Math.Clamp(configured, 1, 3650);
    }

    private static int? GetTranscriptRetentionDaysOrNull()
    {
        var configured = SettingsService.Current.TranscriptRetentionDays;

        if (configured < 0)
            configured = 90;

        if (configured == 0)
            return null;

        return Math.Clamp(configured, 1, 3650);
    }

    private static int GetLoadWindowDays()
    {
        return GetRetentionDaysOrNull() ?? 3650;
    }

    private static TerminalTranscriptEntry? ParseTranscriptMetadata(string filePath)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            var capturedAt = fileInfo.LastWriteTime;
            string workspaceId = string.Empty;
            string surfaceId = string.Empty;
            string paneId = string.Empty;
            string reason = string.Empty;
            string? workingDirectory = null;

            foreach (var line in File.ReadLines(filePath).Take(16))
            {
                if (!line.StartsWith("#", StringComparison.Ordinal))
                    break;

                var payload = line.TrimStart('#').Trim();
                int colon = payload.IndexOf(':');
                if (colon <= 0)
                    continue;

                var key = payload[..colon].Trim();
                var value = payload[(colon + 1)..].Trim();

                switch (key)
                {
                    case "captured-at":
                        if (DateTime.TryParse(value, out var parsedAt))
                            capturedAt = parsedAt;
                        break;
                    case "workspace-id":
                        workspaceId = value;
                        break;
                    case "surface-id":
                        surfaceId = value;
                        break;
                    case "pane-id":
                        paneId = value;
                        break;
                    case "reason":
                        reason = value;
                        break;
                    case "working-directory":
                        workingDirectory = value == "-" ? null : value;
                        break;
                }
            }

            return new TerminalTranscriptEntry
            {
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                CapturedAt = capturedAt,
                WorkspaceId = workspaceId,
                SurfaceId = surfaceId,
                PaneId = paneId,
                WorkingDirectory = workingDirectory,
                Reason = string.IsNullOrWhiteSpace(reason) ? "snapshot" : reason,
                SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
            };
        }
        catch
        {
            return null;
        }
    }

    private string SanitizeTranscriptText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return RedactSecrets(text);
    }

    private static bool TryParseLogFileDate(string? name, out DateOnly date) =>
        DateOnly.TryParseExact(name, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out date);

    private static List<string> SafeEnumerate(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(dir, pattern).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* locked / already gone */ }
    }

    /// <summary>
    /// Reads all lines while tolerating a concurrent writer/appender (FileShare.ReadWrite).
    /// Returns nothing if the file is missing or unreadable.
    /// </summary>
    private static List<string> ReadLinesShared(string path)
    {
        var lines = new List<string>();
        try
        {
            if (!File.Exists(path))
                return lines;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
                lines.Add(line);
        }
        catch
        {
            // Unreadable: treat as empty.
        }

        return lines;
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static void WriteAllLinesAtomic(string path, IEnumerable<string> lines)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(tempPath, lines);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static string ShortId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "na";

        var cleaned = value.Trim();
        return cleaned.Length <= 8 ? cleaned : cleaned[..8];
    }

    private static string SanitizeFileNameSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "snapshot";

        var chars = value
            .Trim()
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray();

        var normalized = new string(chars).Trim('-');
        if (string.IsNullOrWhiteSpace(normalized))
            return "snapshot";

        while (normalized.Contains("--", StringComparison.Ordinal))
            normalized = normalized.Replace("--", "-", StringComparison.Ordinal);

        return normalized;
    }

    /// <summary>
    /// Heuristic for the manual-input fallback: decides whether a lone submitted line is more
    /// likely a secret typed at a password prompt than a command. Anything with whitespace,
    /// paths, executable/cmdlet-like names (Get-Process, docker-compose, python3.11) and variable
    /// references are commands. Known credential formats, words like "password"/"token", tokens
    /// with password punctuation (P@ssw0rd!) or long high-entropy strings are treated as secrets.
    /// </summary>
    private static bool LooksLikeSecretInput(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (value.Any(char.IsWhiteSpace))
            return false;

        if (value.Contains('/') || value.Contains('\\') || value.StartsWith(".", StringComparison.Ordinal))
            return false;

        if (KnownTokenRegex.IsMatch(value))
            return true;

        var lower = value.ToLowerInvariant();
        if (lower.Contains("password") || lower.Contains("passwd") || lower.Contains("token") || lower.Contains("secret"))
            return true;

        if (VariableReferenceRegex.IsMatch(value))
            return false;

        if (CommandNameRegex.IsMatch(value))
        {
            // Executable-like names are commands unless they look like a password
            // ("Passw0rd", "Hunter22X": mixed case with digits in a single segment) or a pasted
            // random key (long, high entropy, letters and digits).
            if (value.Split(['-', '.', '+']).Any(LooksHighEntropy))
                return true;

            bool singleSegment = value.IndexOfAny(['-', '.', '+', '_']) < 0;
            return singleSegment
                && value.Any(char.IsDigit)
                && value.Any(char.IsUpper)
                && value.Any(char.IsLower);
        }

        // Characters that never appear in command names (!@#$%^&* ...) are typical of passwords.
        bool anyLetter = value.Any(char.IsLetter);
        bool anyDigit = value.Any(char.IsDigit);
        bool anySpecial = value.Any(ch => !char.IsLetterOrDigit(ch));
        return value.Length >= 6 && anyLetter && (anyDigit || anySpecial);
    }

    private static bool LooksHighEntropy(string value)
    {
        if (value.Length < 20 || !value.Any(char.IsDigit) || !value.Any(char.IsLetter))
            return false;

        var counts = new Dictionary<char, int>();
        foreach (var ch in value)
            counts[ch] = counts.TryGetValue(ch, out var c) ? c + 1 : 1;

        double entropy = 0;
        foreach (var c in counts.Values)
        {
            double p = (double)c / value.Length;
            entropy -= p * Math.Log2(p);
        }

        return entropy >= 3.5;
    }

    private static int? ParseExitCode(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        var text = payload.Trim();

        if (int.TryParse(text, out var directCode))
            return directCode;

        var semicolonIndex = text.LastIndexOf(';');
        if (semicolonIndex >= 0)
        {
            var codeStr = text[(semicolonIndex + 1)..].Trim();
            if (int.TryParse(codeStr, out var code))
                return code;
        }

        return null;
    }
}
