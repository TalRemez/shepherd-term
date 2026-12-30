using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Cmux.Core.Services;

namespace Cmux.Tests;

/// <summary>In-memory panes: records every write instead of typing into a shell.</summary>
internal sealed class FakeTeamsPaneHost : ITeamsPaneHost
{
    private readonly ConcurrentDictionary<string, TeamsPaneInfo> _panes = new();
    private readonly object _lock = new();
    private readonly List<(string Pane, byte[] Data)> _writes = [];

    public void Add(TeamsPaneRef pane, string workspaceName, string paneTitle) =>
        _panes[pane.PaneId] = new TeamsPaneInfo(workspaceName, paneTitle);

    public void Remove(string paneId) => _panes.TryRemove(paneId, out _);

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
}

/// <summary>
/// A <see cref="TeamsAskService"/> over a temp folder (answers, state, log): never the real
/// OneDrive or %LOCALAPPDATA%. Clock and delays are fake.
/// </summary>
internal sealed class AskHarness : IDisposable
{
    public const string Me = "tal@contoso.com";

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "cmux-ask-test-" + Guid.NewGuid().ToString("N"));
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

    public TeamsAskService CreateService() => new(
        () => Options, Host, StatePath, LogPath, () => Now,
        (d, _) => { Delays.Enqueue(d); return Task.CompletedTask; })
    {
        StableFor = TimeSpan.FromSeconds(1),
        RescanInterval = TimeSpan.FromHours(1),
    };

    /// <summary>Simulates a cmux restart: a fresh service over the same state file.</summary>
    public void Restart()
    {
        Service.Dispose();
        Service = CreateService();
    }

    public TeamsQuestion Ask(TeamsPaneRef pane) =>
        Service.IssueQuestion(pane, "Backend", pane == PaneA ? "Claude A" : "Claude B")!;

    /// <summary>What the flow writes: the body of "Post adaptive card and wait for a response".</summary>
    public static string AnswerJson(string questionId, string action, string? text = null, string? upn = Me, string shape = "data")
    {
        var data = new Dictionary<string, object?> { ["questionId"] = questionId, ["action"] = action, ["answer"] = text ?? "" };
        object? responder = upn == null ? null : new { userPrincipalName = upn, displayName = "Tal", id = "29:abc" };
        object doc = shape switch
        {
            "flat" => data,
            "body" => new { body = new { responseTime = "2026-12-29T13:00:05Z", responder, data } },
            _ => new { responseTime = "2026-12-29T13:00:05Z", responder, submitActionId = "Send", messageId = "1", data },
        };
        return JsonSerializer.Serialize(doc);
    }

    public Task<TeamsAnswerDecision> Answer(string questionId, string action, string? text = null, string? upn = Me, string? fileStem = null) =>
        Service.Processor.HandleAsync(new TeamsAnswerFile(
            Path.Combine(Answers, (fileStem ?? questionId) + ".json"),
            AnswerJson(questionId, action, text, upn),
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
