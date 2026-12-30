using System.Globalization;

namespace ShepherdTerm.Core.Services;

public enum TeamsRoundTripState
{
    Idle,
    Sending,
    Waiting,
    Succeeded,
    SendFailed,
    TimedOut,
    NoAnswersFolder,
}

/// <summary>
/// Settings → "Test round trip" (the non-UI part): sends a pane-less question card, then waits
/// for its answer file. UI polls <see cref="Tick"/> (for the timeout) and shows <see cref="StatusText"/>.
/// </summary>
public sealed class TeamsRoundTripTest : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    public const string WaitingText = "Waiting for your answer in Teams…";
    public const string TimedOutText =
        "No answer after 5 minutes. Open Power Automate → My flows → your Shepherd Term flow → Run history to see where it stopped (the answer file should appear in the answers folder).";

    public const string NoAnswersFolderText =
        "Card sent (check Teams), but Shepherd Term can't receive answers: no OneDrive found (%OneDriveCommercial% / %OneDrive%). Choose an answers folder above.";

    private readonly TeamsAskService _ask;
    private readonly Func<string, Task<TeamsSendResult>> _send;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _timeout;
    private readonly Func<string?> _recipient;
    private readonly object _lock = new();
    private string? _questionId;
    private DateTimeOffset _sentAt;

    /// <param name="send">Posts the payload JSON to the webhook (never throws).</param>
    /// <param name="recipient">The user's Teams UPN for the payload's <c>recipient</c>.</param>
    public TeamsRoundTripTest(
        TeamsAskService ask,
        Func<string, Task<TeamsSendResult>> send,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? timeout = null,
        Func<string?>? recipient = null)
    {
        _recipient = recipient ?? (() => null);
        _ask = ask;
        _send = send;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _timeout = timeout ?? DefaultTimeout;
        _ask.Processor.Answered += OnAnswered;
    }

    public TeamsRoundTripState State { get; private set; } = TeamsRoundTripState.Idle;
    public string StatusText { get; private set; } = "";
    public string? QuestionId { get { lock (_lock) return _questionId; } }

    /// <summary>Raised (possibly on a background thread) whenever <see cref="StatusText"/> changes.</summary>
    public event Action<string>? StatusChanged;

    /// <param name="answersFolder">Where the answer should arrive (null = none found: the test can't complete).</param>
    public async Task StartAsync(string? answersFolder)
    {
        var question = _ask.IssueTestQuestion();
        lock (_lock)
        {
            _questionId = question.Id;
            _sentAt = _utcNow();
        }
        Set(TeamsRoundTripState.Sending, "Sending test question…");

        var result = await _send(TeamsCardBuilder.BuildTestQuestionJson(question.Id, _utcNow().UtcDateTime, _recipient())).ConfigureAwait(false);
        lock (_lock)
        {
            // The answer may already have arrived (fast flows / tests).
            if (State == TeamsRoundTripState.Succeeded)
                return;
        }
        if (!result.Success)
            Set(TeamsRoundTripState.SendFailed, result.Message);
        else if (answersFolder == null)
            Set(TeamsRoundTripState.NoAnswersFolder, NoAnswersFolderText);
        else
            Set(TeamsRoundTripState.Waiting, WaitingText);
    }

    /// <summary>Call periodically (e.g. every second) to apply the timeout.</summary>
    public void Tick()
    {
        bool timedOut;
        lock (_lock)
            timedOut = State == TeamsRoundTripState.Waiting && _utcNow() - _sentAt >= _timeout;
        if (timedOut)
            Set(TeamsRoundTripState.TimedOut, TimedOutText);
    }

    private void OnAnswered(TeamsAnsweredEvent e)
    {
        TimeSpan elapsed;
        lock (_lock)
        {
            if (_questionId == null || !string.Equals(e.Question.Id, _questionId, StringComparison.OrdinalIgnoreCase))
                return;
            elapsed = _utcNow() - _sentAt;
        }
        var seconds = Math.Max(0, (int)Math.Round(elapsed.TotalSeconds));
        Set(TeamsRoundTripState.Succeeded, $"✅ Round trip works (answered from Teams in {seconds.ToString(CultureInfo.InvariantCulture)} s)");
    }

    private void Set(TeamsRoundTripState state, string text)
    {
        lock (_lock)
        {
            State = state;
            StatusText = text;
        }
        try { StatusChanged?.Invoke(text); } catch { }
    }

    public void Dispose() => _ask.Processor.Answered -= OnAnswered;
}
