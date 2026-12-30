using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Tests;

/// <summary>In-memory panes: records every write instead of typing into a shell.</summary>
internal sealed class FakeTeamsPaneHost : ITeamsPaneHost
{
    private readonly ConcurrentDictionary<string, TeamsPaneInfo> _panes = new();
    private readonly object _lock = new();
    private readonly List<(string Pane, byte[] Data)> _writes = [];

    private readonly List<TeamsPaneRef> _order = [];

    public void Add(TeamsPaneRef pane, string workspaceName, string paneTitle)
    {
        _panes[pane.PaneId] = new TeamsPaneInfo(workspaceName, paneTitle);
        lock (_lock)
        {
            _order.RemoveAll(p => p.PaneId == pane.PaneId);
            _order.Add(pane);
        }
    }

    public void Remove(string paneId)
    {
        _panes.TryRemove(paneId, out _);
        lock (_lock) _order.RemoveAll(p => p.PaneId == paneId);
    }

    public IReadOnlyList<TeamsPaneEntry> ListPanes()
    {
        lock (_lock)
            return _order.Select(p => _panes.TryGetValue(p.PaneId, out var i) ? new TeamsPaneEntry(p, i.WorkspaceName, i.PaneTitle) : null)
                .Where(e => e != null).Select(e => e!).ToList();
    }

    public TeamsPaneInfo? FindPane(TeamsPaneRef pane) => _panes.TryGetValue(pane.PaneId, out var info) ? info : null;

    public bool Write(TeamsPaneRef pane, byte[] data)
    {
        if (!_panes.ContainsKey(pane.PaneId))
            return false;
        lock (_lock) _writes.Add((pane.PaneId, data.ToArray()));
        return true;
    }

    /// <summary>Each write to the pane, decoded (one entry per write call).</summary>
    public List<string> Writes(string paneId)
    {
        lock (_lock) return _writes.Where(w => w.Pane == paneId).Select(w => Encoding.UTF8.GetString(w.Data)).ToList();
    }

    public string Typed(string paneId) => string.Concat(Writes(paneId));

    public int TotalWrites
    {
        get { lock (_lock) return _writes.Count; }
    }

    private readonly List<(string Pane, Action<byte[]> OnOutput)> _watchers = [];

    public IDisposable? WatchOutput(TeamsPaneRef pane, Action<byte[]> onOutput)
    {
        if (!_panes.ContainsKey(pane.PaneId))
            return null;
        var entry = (pane.PaneId, onOutput);
        lock (_lock) _watchers.Add(entry);
        return new Unwatch(() => { lock (_lock) _watchers.Remove(entry); });
    }

    /// <summary>Output watchers currently subscribed to the pane.</summary>
    public int Watchers(string paneId)
    {
        lock (_lock) return _watchers.Count(w => w.Pane == paneId);
    }

    /// <summary>Simulates the pane printing <paramref name="text"/>.</summary>
    public void Output(string paneId, string text)
    {
        List<Action<byte[]>> targets;
        lock (_lock) targets = _watchers.Where(w => w.Pane == paneId).Select(w => w.OnOutput).ToList();
        foreach (var t in targets)
            t(Encoding.UTF8.GetBytes(text));
    }

    private sealed class Unwatch(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    // Pane state for stale-answer detection; panes without one report null (no signal).
    private readonly ConcurrentDictionary<string, TeamsPaneSnapshot> _states = new();

    /// <summary>Gives the pane a known state (shell integration / shell process id available).</summary>
    public void SetState(string paneId, long promptCount = 0, bool? shellHasChild = null) =>
        _states[paneId] = new TeamsPaneSnapshot(promptCount, shellHasChild);

    /// <summary>Simulates the shell drawing a prompt (OSC 133;A or 9;9).</summary>
    public void Prompt(string paneId) =>
        _states.AddOrUpdate(paneId, _ => new TeamsPaneSnapshot(1, null), (_, s) => s with { PromptCount = s.PromptCount + 1 });

    /// <summary>Simulates the shell's child process (the agent) starting or exiting.</summary>
    public void SetShellHasChild(string paneId, bool? hasChild) =>
        _states.AddOrUpdate(paneId, _ => new TeamsPaneSnapshot(0, hasChild), (_, s) => s with { ShellHasChild = hasChild });

    public TeamsPaneSnapshot? Snapshot(TeamsPaneRef pane) =>
        _panes.ContainsKey(pane.PaneId) && _states.TryGetValue(pane.PaneId, out var s) ? s : null;
}

/// <summary>
/// A <see cref="TeamsAskService"/> over a temp folder (answers, state, log): never the real
/// OneDrive or %LOCALAPPDATA%. Clock and delays are fake.
/// </summary>
internal sealed class AskHarness : IDisposable
{
    public const string Me = "tal@contoso.com";

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "sterm-ask-test-" + Guid.NewGuid().ToString("N"));
    public string Answers => Path.Combine(Root, "answers");
    public string StatePath => Path.Combine(Root, "teams-ask-state.json");
    public string LogPath => Path.Combine(Root, "teams-inbound.log");
    public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);
    public ConcurrentQueue<TimeSpan> Delays { get; } = new();
    public FakeTeamsPaneHost Host { get; } = new();
    public TeamsAskOptions Options { get; set; }
    public TeamsAskService Service { get; private set; }

    public TeamsPaneRef PaneA { get; } = new("ws-1", "surface-1", "pane-a");
    public TeamsPaneRef PaneB { get; } = new("ws-1", "surface-1", "pane-b");

    public AskHarness()
    {
        Directory.CreateDirectory(Root);
        Options = new TeamsAskOptions { Enabled = true, AnswersFolder = Answers };
        Host.Add(PaneA, "Backend", "Claude A");
        Host.Add(PaneB, "Backend", "Claude B");
        Service = CreateService();
    }

    /// <summary>The follow-up windows that were waited for (fake: they end on <see cref="ElapseFollowUpAsync"/>).</summary>
    public ConcurrentQueue<TimeSpan> FollowUpDelays { get; } = new();
    private volatile TaskCompletionSource _followUpGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends every running follow-up window and waits for the follow-up decisions (and sends).</summary>
    public async Task ElapseFollowUpAsync()
    {
        _followUpGate.TrySetResult();
        await Service.FollowUps.WhenIdle().WaitAsync(TimeSpan.FromSeconds(10));
        _followUpGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public TeamsAskService CreateService() => new(
        () => Options, Host, StatePath, LogPath, () => Now,
        (d, _) => { Delays.Enqueue(d); return Task.CompletedTask; },
        (d, _) => { FollowUpDelays.Enqueue(d); return _followUpGate.Task; })
    {
        StableFor = TimeSpan.FromSeconds(1),
        RescanInterval = TimeSpan.FromHours(1),
    };

    /// <summary>Simulates a Shepherd Term restart: a fresh service over the same state file.</summary>
    public void Restart()
    {
        Service.Dispose();
        Service = CreateService();
    }

    public TeamsQuestion Ask(TeamsPaneRef pane) =>
        Service.IssueQuestion(pane, "Backend", pane == PaneA ? "Claude A" : "Claude B")!;

    /// <summary>What the flow writes: the body of "Post adaptive card and wait for a response".</summary>
    public static string AnswerJson(string questionId, string action, string? text = null, string? upn = Me, string shape = "data", string? pane = null)
    {
        var data = new Dictionary<string, object?> { ["questionId"] = questionId, ["action"] = action, ["answer"] = text ?? "" };
        if (pane != null)
            data["pane"] = pane;
        object? responder = upn == null ? null : new { userPrincipalName = upn, displayName = "Tal", id = "29:abc" };
        object doc = shape switch
        {
            "flat" => data,
            "body" => new { body = new { responseTime = "2026-12-29T13:00:05Z", responder, data } },
            _ => new { responseTime = "2026-12-29T13:00:05Z", responder, submitActionId = "Send", messageId = "1", data },
        };
        return JsonSerializer.Serialize(doc);
    }

    public Task<TeamsAnswerDecision> Answer(string questionId, string action, string? text = null, string? upn = Me, string? fileStem = null, string? pane = null) =>
        Service.Processor.HandleAsync(new TeamsAnswerFile(
            Path.Combine(Answers, (fileStem ?? questionId) + ".json"),
            AnswerJson(questionId, action, text, upn, pane: pane),
            Now));

    /// <summary>Drops an answer file the way OneDrive would deliver it.</summary>
    public string DropAnswer(string questionId, string action, string? text = null, string? upn = Me)
    {
        Directory.CreateDirectory(Answers);
        var path = Path.Combine(Answers, questionId + ".json");
        File.WriteAllText(path, AnswerJson(questionId, action, text, upn));
        return path;
    }

    public void Dispose()
    {
        Service.Dispose();
        try { Directory.Delete(Root, recursive: true); } catch { }
    }
}

/// <summary>Records webhook posts; never sends real HTTP.</summary>
internal sealed class RecordingHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<string> _bodies = new();
    public HttpStatusCode Status { get; set; } = HttpStatusCode.Accepted;

    public IReadOnlyList<string> Bodies => _bodies.ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _bodies.Enqueue(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(Status) { Content = new StringContent("") };
    }
}
