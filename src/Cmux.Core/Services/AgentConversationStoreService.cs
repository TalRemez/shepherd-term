using System.Text;
using System.Text.Json;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

public sealed class AgentConversationStoreService
{
    private static readonly string DefaultRootDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "agent");

    private readonly string RootDir;
    private readonly string ThreadsDir;
    private readonly string ThreadsIndexPath;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions JsonLineOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly object _lock = new();
    private readonly Dictionary<string, AgentConversationThread> _threads = new(StringComparer.Ordinal);

    public event Action? StoreChanged;

    public AgentConversationStoreService() : this(DefaultRootDir)
    {
    }

    /// <summary>
    /// Creates a store rooted at <paramref name="rootDirectory"/> instead of
    /// %LOCALAPPDATA%\cmux\agent (used by tests).
    /// </summary>
    public AgentConversationStoreService(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDir = rootDirectory;
        ThreadsDir = Path.Combine(RootDir, "threads");
        ThreadsIndexPath = Path.Combine(RootDir, "threads.json");
        EnsureStorage();
        LoadThreadsIndex();
    }

    public string GetRootDirectoryPath()
    {
        EnsureStorage();
        return RootDir;
    }

    public AgentConversationThread CreateThread(string workspaceId, string surfaceId, string paneId, string agentName)
    {
        lock (_lock)
        {
            EnsureStorage();

            var createdAt = DateTime.UtcNow;
            var thread = new AgentConversationThread
            {
                Id = Guid.NewGuid().ToString("N"),
                WorkspaceId = workspaceId ?? "",
                SurfaceId = surfaceId ?? "",
                PaneId = paneId ?? "",
                AgentName = string.IsNullOrWhiteSpace(agentName) ? "assistant" : agentName.Trim(),
                Title = $"{(string.IsNullOrWhiteSpace(agentName) ? "assistant" : agentName.Trim())} · {createdAt.ToLocalTime():yyyy-MM-dd HH:mm}",
                CreatedAtUtc = createdAt,
                UpdatedAtUtc = createdAt,
            };

            _threads[thread.Id] = thread;
            PersistThreadsIndex();
            NotifyChanged();
            return CloneThread(thread);
        }
    }

    public AgentConversationThread? GetThread(string threadId)
    {
        lock (_lock)
        {
            if (!_threads.TryGetValue(threadId, out var thread))
                return null;

            return CloneThread(thread);
        }
    }

    public IReadOnlyList<AgentConversationThread> GetThreads(string workspaceId, string surfaceId, string paneId, int maxEntries = 200)
    {
        lock (_lock)
        {
            var filterByWorkspace = !string.IsNullOrWhiteSpace(workspaceId);
            var filterBySurface = !string.IsNullOrWhiteSpace(surfaceId);
            var filterByPane = !string.IsNullOrWhiteSpace(paneId);
            return _threads.Values
                .Where(t => (!filterByWorkspace || string.Equals(t.WorkspaceId, workspaceId ?? "", StringComparison.Ordinal))
                            && (!filterBySurface || string.Equals(t.SurfaceId, surfaceId ?? "", StringComparison.Ordinal))
                            && (!filterByPane || string.Equals(t.PaneId, paneId ?? "", StringComparison.Ordinal)))
                .OrderByDescending(t => t.UpdatedAtUtc)
                .Take(Math.Max(1, maxEntries))
                .Select(CloneThread)
                .ToList()
                .AsReadOnly();
        }
    }

    public IReadOnlyList<AgentConversationThread> SearchThreads(string workspaceId, string surfaceId, string paneId, string query, int maxEntries = 200)
    {
        lock (_lock)
        {
            var trimmed = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                return GetThreads(workspaceId, surfaceId, paneId, maxEntries);

            var filterByWorkspace = !string.IsNullOrWhiteSpace(workspaceId);
            var filterBySurface = !string.IsNullOrWhiteSpace(surfaceId);
            var filterByPane = !string.IsNullOrWhiteSpace(paneId);
            return _threads.Values
                .Where(t => (!filterByWorkspace || string.Equals(t.WorkspaceId, workspaceId ?? "", StringComparison.Ordinal))
                            && (!filterBySurface || string.Equals(t.SurfaceId, surfaceId ?? "", StringComparison.Ordinal))
                            && (!filterByPane || string.Equals(t.PaneId, paneId ?? "", StringComparison.Ordinal)))
                .Where(t => t.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                            || t.LastMessagePreview.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                            || t.AgentName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => t.UpdatedAtUtc)
                .Take(Math.Max(1, maxEntries))
                .Select(CloneThread)
                .ToList()
                .AsReadOnly();
        }
    }

    public IReadOnlyList<AgentConversationMessage> GetMessages(string threadId, int maxEntries = 1000)
    {
        lock (_lock)
        {
            if (!IsSafeThreadId(threadId))
                return [];

            var path = GetThreadMessagesPath(threadId);
            if (!File.Exists(path))
                return [];

            var messages = new List<AgentConversationMessage>();
            try
            {
                ReadMessagesFromFile(path, messages);
            }
            catch
            {
                // Unreadable file (locked / permissions): behave as empty rather than crash the UI.
                return [];
            }

            return messages
                .OrderBy(m => m.CreatedAtUtc)
                .TakeLast(Math.Max(1, maxEntries))
                .Select(CloneMessage)
                .ToList()
                .AsReadOnly();
        }
    }

    public AgentConversationMessage AppendMessage(AgentConversationMessage message)
    {
        lock (_lock)
        {
            EnsureStorage();

            if (message == null)
                throw new ArgumentNullException(nameof(message));

            if (string.IsNullOrWhiteSpace(message.ThreadId))
                throw new InvalidOperationException("ThreadId is required to append a message.");

            if (!_threads.TryGetValue(message.ThreadId, out var thread) || !IsSafeThreadId(message.ThreadId))
                throw new InvalidOperationException($"Conversation thread '{message.ThreadId}' was not found.");

            if (string.IsNullOrWhiteSpace(message.Id))
                message.Id = Guid.NewGuid().ToString("N");

            if (message.CreatedAtUtc == default)
                message.CreatedAtUtc = DateTime.UtcNow;

            message.Content ??= "";
            message.Role = string.IsNullOrWhiteSpace(message.Role) ? "user" : message.Role.Trim().ToLowerInvariant();

            var path = GetThreadMessagesPath(message.ThreadId);
            var line = JsonSerializer.Serialize(message, JsonLineOptions);
            File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);

            thread.MessageCount++;
            thread.UpdatedAtUtc = message.CreatedAtUtc;
            thread.TotalInputTokens += Math.Max(0, message.InputTokens);
            thread.TotalOutputTokens += Math.Max(0, message.OutputTokens);
            thread.TotalTokens += Math.Max(0, message.TotalTokens);
            if (message.IsCompactionSummary)
                thread.CompactionCount++;

            thread.LastMessagePreview = BuildPreview(message.Content);

            PersistThreadsIndex();
            NotifyChanged();

            return CloneMessage(message);
        }
    }

    private static AgentConversationThread CloneThread(AgentConversationThread source)
    {
        return new AgentConversationThread
        {
            Id = source.Id,
            WorkspaceId = source.WorkspaceId,
            SurfaceId = source.SurfaceId,
            PaneId = source.PaneId,
            AgentName = source.AgentName,
            Title = source.Title,
            CreatedAtUtc = source.CreatedAtUtc,
            UpdatedAtUtc = source.UpdatedAtUtc,
            MessageCount = source.MessageCount,
            TotalInputTokens = source.TotalInputTokens,
            TotalOutputTokens = source.TotalOutputTokens,
            TotalTokens = source.TotalTokens,
            CompactionCount = source.CompactionCount,
            LastMessagePreview = source.LastMessagePreview,
        };
    }

    private static AgentConversationMessage CloneMessage(AgentConversationMessage source)
    {
        return new AgentConversationMessage
        {
            Id = source.Id,
            ThreadId = source.ThreadId,
            CreatedAtUtc = source.CreatedAtUtc,
            Role = source.Role,
            Content = source.Content,
            Provider = source.Provider,
            Model = source.Model,
            ToolName = source.ToolName,
            InputTokens = source.InputTokens,
            OutputTokens = source.OutputTokens,
            TotalTokens = source.TotalTokens,
            IsCompactionSummary = source.IsCompactionSummary,
        };
    }

    private string GetThreadMessagesPath(string threadId)
    {
        return Path.Combine(ThreadsDir, $"{threadId}.jsonl");
    }

    /// <summary>
    /// Thread ids become file names; reject anything that could escape the threads directory
    /// (path separators, "..", invalid file-name characters).
    /// </summary>
    private static bool IsSafeThreadId(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId) || threadId.Length > 128)
            return false;
        if (threadId.Contains("..", StringComparison.Ordinal))
            return false;
        return threadId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && threadId.IndexOf('/') < 0 && threadId.IndexOf('\\') < 0 && threadId.IndexOf(':') < 0;
    }

    private void EnsureStorage()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(ThreadsDir);
    }

    private void LoadThreadsIndex()
    {
        lock (_lock)
        {
            _threads.Clear();

            bool indexUsable = false;
            bool indexExists = File.Exists(ThreadsIndexPath);
            if (indexExists)
            {
                try
                {
                    var json = File.ReadAllText(ThreadsIndexPath, Encoding.UTF8);
                    var list = JsonSerializer.Deserialize<List<AgentConversationThread?>>(json, JsonOptions);
                    if (list != null)
                    {
                        indexUsable = true;
                        foreach (var t in list)
                        {
                            if (t == null || !IsSafeThreadId(t.Id))
                                continue;
                            NormalizeThread(t);
                            _threads[t.Id] = t;
                        }
                    }
                }
                catch
                {
                    // Fall through to rebuild below.
                }

                // Keep a copy of the unreadable index before it gets rewritten.
                if (!indexUsable)
                    BackupCorruptIndex();
            }

            // The message files are the source of truth: re-create index entries for any thread
            // whose entry is missing (corrupt/deleted index, crash between the two writes).
            bool recovered = RecoverThreadsFromMessageFiles();
            if (recovered || (indexExists && !indexUsable))
                PersistThreadsIndex();
        }
    }

    private static void NormalizeThread(AgentConversationThread t)
    {
        t.WorkspaceId ??= "";
        t.SurfaceId ??= "";
        t.PaneId ??= "";
        t.AgentName = string.IsNullOrWhiteSpace(t.AgentName) ? "assistant" : t.AgentName;
        t.Title ??= "Conversation";
        t.LastMessagePreview ??= "";
    }

    private void BackupCorruptIndex()
    {
        try
        {
            File.Copy(ThreadsIndexPath, $"{ThreadsIndexPath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fff}", overwrite: true);
        }
        catch
        {
            // Best effort.
        }
    }

    private bool RecoverThreadsFromMessageFiles()
    {
        bool added = false;
        try
        {
            if (!Directory.Exists(ThreadsDir))
                return false;

            foreach (var file in Directory.EnumerateFiles(ThreadsDir, "*.jsonl"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!IsSafeThreadId(id) || _threads.ContainsKey(id))
                    continue;

                var messages = new List<AgentConversationMessage>();
                try { ReadMessagesFromFile(file, messages); } catch { continue; }

                var ordered = messages.OrderBy(m => m.CreatedAtUtc).ToList();
                var thread = new AgentConversationThread
                {
                    Id = id,
                    Title = "Recovered conversation",
                    CreatedAtUtc = ordered.Count > 0 ? ordered[0].CreatedAtUtc : File.GetCreationTimeUtc(file),
                    UpdatedAtUtc = ordered.Count > 0 ? ordered[^1].CreatedAtUtc : File.GetLastWriteTimeUtc(file),
                    MessageCount = ordered.Count,
                    TotalInputTokens = ordered.Sum(m => Math.Max(0, m.InputTokens)),
                    TotalOutputTokens = ordered.Sum(m => Math.Max(0, m.OutputTokens)),
                    TotalTokens = ordered.Sum(m => Math.Max(0, m.TotalTokens)),
                    CompactionCount = ordered.Count(m => m.IsCompactionSummary),
                    LastMessagePreview = ordered.Count > 0 ? BuildPreview(ordered[^1].Content) : "",
                };
                _threads[id] = thread;
                added = true;
            }
        }
        catch
        {
            // Best effort recovery.
        }

        return added;
    }

    private static string BuildPreview(string? content)
    {
        var preview = (content ?? "").Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (preview.Length > 160)
            preview = preview[..160] + "...";
        return preview;
    }

    /// <summary>
    /// Writes the index atomically (unique temp file + replace). Failures are swallowed: the
    /// message files remain the source of truth and missing entries are rebuilt on load.
    /// </summary>
    private void PersistThreadsIndex()
    {
        var list = _threads.Values
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToList();

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(RootDir);
            var json = JsonSerializer.Serialize(list, JsonOptions);
            tempPath = ThreadsIndexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, ThreadsIndexPath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Best effort.
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private void NotifyChanged()
    {
        try { StoreChanged?.Invoke(); } catch { }
    }

    private static void ReadMessagesFromFile(string filePath, List<AgentConversationMessage> output)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (bytes.Length == 0)
            return;

        ReadOnlySpan<byte> payload = bytes;
        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            payload = payload[3..];

        if (payload.Length == 0)
            return;

        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                AllowMultipleValues = true,
            });

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                    continue;

                using var doc = JsonDocument.ParseValue(ref reader);
                var msg = JsonSerializer.Deserialize<AgentConversationMessage>(doc.RootElement.GetRawText(), JsonLineOptions);
                if (msg != null)
                    output.Add(msg);
            }
        }
        catch
        {
            output.Clear();

            // Fallback for legacy malformed content.
            foreach (var line in File.ReadLines(filePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    var normalizedLine = line.TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(normalizedLine))
                        continue;
                    var msg = JsonSerializer.Deserialize<AgentConversationMessage>(normalizedLine, JsonLineOptions);
                    if (msg != null)
                        output.Add(msg);
                }
                catch
                {
                    // Ignore malformed lines.
                }
            }
        }
    }
}
