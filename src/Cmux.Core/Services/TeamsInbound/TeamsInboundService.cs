using System.Text.Json.Nodes;

namespace Cmux.Core.Services;

/// <summary>
/// Two-way Teams: issues reply codes for outbound cards and routes replies that a Power Automate
/// flow drops (as JSON files) into a OneDrive-synced inbox folder. Composes
/// <see cref="TeamsInboxWatcher"/> → <see cref="TeamsInboundParser"/> → <see cref="TeamsInboundProcessor"/>.
/// All paths are injectable; nothing here touches the real profile unless the app passes those paths.
/// </summary>
public sealed class TeamsInboundService : IDisposable
{
    private readonly Func<TeamsInboundOptions> _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _lock = new();
    private TeamsInboxWatcher? _watcher;

    public TeamsInboundService(
        Func<TeamsInboundOptions> options,
        ITeamsInboundPaneHost host,
        Func<JsonObject, CancellationToken, Task> sendCard,
        string? statePath,
        string? logPath,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<int, int>? random = null)
    {
        _options = options;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        Store = new TeamsInboundStateStore(statePath);
        Log = new TeamsInboundLog(logPath, _utcNow);
        Codes = new TeamsReplyCodeRegistry(Store, _utcNow, random);
        Processor = new TeamsInboundProcessor(Store, Codes, host, sendCard, options, Log, _utcNow, delay);
    }

    public TeamsInboundStateStore Store { get; }
    public TeamsInboundLog Log { get; }
    public TeamsReplyCodeRegistry Codes { get; }
    public TeamsInboundProcessor Processor { get; }

    /// <summary>Folder being watched, or null when stopped.</summary>
    public string? WatchedFolder
    {
        get { lock (_lock) return _watcher?.Folder; }
    }

    public bool IsRunning => WatchedFolder != null;

    /// <summary>Test hooks for the watcher created by <see cref="Apply"/>.</summary>
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Starts, restarts or stops watching according to the current options.</summary>
    public void Apply()
    {
        var options = _options();
        var folder = options.Enabled ? options.InboxFolder : null;
        lock (_lock)
        {
            if (folder != null && _watcher != null && string.Equals(_watcher.Folder, folder, StringComparison.OrdinalIgnoreCase))
                return;

            if (_watcher != null)
            {
                _watcher.Dispose();
                _watcher = null;
                Log.Write("STOPPED");
            }

            if (folder == null)
                return;

            _watcher = CreateWatcher(folder);
            _watcher.Start();
            Log.Write("STARTED watching inbox");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    /// <summary>Creates (without starting) a watcher bound to this service; tests drive it with ScanOnceAsync.</summary>
    public TeamsInboxWatcher CreateWatcher(string folder) =>
        new(folder, HandleFileAsync, _utcNow, Log)
        {
            StableFor = StableFor,
            RescanInterval = RescanInterval,
        };

    /// <summary>
    /// Reply code for an outbound notification card, or null when replies are off, unpaired, or the
    /// notification isn't tied to a pane.
    /// </summary>
    public string? IssueReplyCode(TeamsPaneRef? pane, string? workspaceName, string? paneTitle, string? questionSummary)
    {
        var options = _options();
        if (!options.Enabled || pane == null || string.IsNullOrEmpty(pane.PaneId) || Processor.Pairing == null)
            return null;
        var summary = TeamsCardBuilder.Truncate(TeamsCardBuilder.Sanitize(questionSummary).Replace('\n', ' '), 120);
        return Codes.Issue(pane, workspaceName, paneTitle, summary, options.CodeLifetime).Code;
    }

    public async Task<TeamsInboxFileResult> HandleFileAsync(TeamsInboxFile file)
    {
        if (!TeamsInboundParser.TryParse(file.Content, out var message, out var error))
        {
            Log.Write($"REJECTED reason=\"{error}\" file={Path.GetFileName(file.Path)}");
            return new TeamsInboxFileResult(true, error);
        }

        // Flat mappings may omit createdDateTime; the synced file's timestamp is the next best bound.
        if (message.CreatedAt == null)
            message = message with { CreatedAt = file.LastWriteUtc };

        var decision = await Processor.HandleAsync(message, file.Path).ConfigureAwait(false);
        return new TeamsInboxFileResult(decision.IsRejected, decision.Reason);
    }

    public void Dispose() => Stop();
}
