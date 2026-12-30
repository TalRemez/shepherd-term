using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Services.Resume;

/// <summary>The pane resume mode works on (a <see cref="TerminalSession"/>; fakes in tests).</summary>
public interface IResumePane
{
    string PaneId { get; }

    /// <summary>Prompts drawn so far (OSC 133;A / 633;A / 9;12 / 9;9).</summary>
    long PromptCount { get; }

    /// <summary>Shell output arrived.</summary>
    event Action? OutputReceived;

    /// <summary>Types text at the shell's prompt (goes to the shell; never includes Enter).</summary>
    void Type(string text);

    /// <summary>Shows a one-line notice in the pane's buffer only. False when it couldn't be placed.</summary>
    bool ShowNotice(string text);
}

/// <summary><see cref="IResumePane"/> over a real session.</summary>
public sealed class TerminalSessionResumePane : IResumePane
{
    private readonly TerminalSession _session;

    public TerminalSessionResumePane(TerminalSession session)
    {
        _session = session;
        _session.RawOutputReceived += _ => OutputReceived?.Invoke();
    }

    public string PaneId => _session.PaneId;
    public long PromptCount => _session.PromptCount;
    public event Action? OutputReceived;
    public void Type(string text) => _session.Write(text);
    public bool ShowNotice(string text) => _session.WriteLocalNotice(text);
}

/// <summary>How long resume mode waits for the new shell's prompt.</summary>
public sealed record ResumeTimings
{
    /// <summary>No prompt marker (shell without integration): ready after this much output silence.</summary>
    public TimeSpan SilenceFallback { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>After a prompt marker: wait for the rest of the prompt to be drawn (this much quiet)…</summary>
    public TimeSpan SettleQuiet { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>…but no longer than this after the marker.</summary>
    public TimeSpan SettleMax { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Give up (show nothing, type nothing) when the shell never settles.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(50);
    /// <summary>Milliseconds clock (tests substitute a manual one).</summary>
    public Func<long> NowMs { get; init; } = static () => Environment.TickCount64;
}

public enum PromptReadyReason { PromptMarker, Silence, TimedOut, Cancelled }

public sealed record ResumeTypeResult(PromptReadyReason Reason, bool Typed, bool BannerShown);

/// <summary>
/// Waits until a freshly started shell is at its prompt, then shows the restore banner and
/// pre-types the resume command. Never sends Enter: the user decides.
/// </summary>
public static class ResumeTyper
{
    public static async Task<ResumeTypeResult> RunAsync(
        IResumePane pane, string? command, string? banner, ResumeTimings timings, CancellationToken ct = default, long? promptBaseline = null)
    {
        var reason = await WaitForPromptAsync(pane, timings, ct, promptBaseline).ConfigureAwait(false);
        if (reason is PromptReadyReason.TimedOut or PromptReadyReason.Cancelled)
            return new ResumeTypeResult(reason, false, false);

        bool bannerShown = !string.IsNullOrEmpty(banner) && pane.ShowNotice(banner);

        bool typed = false;
        var text = TeamsAnswerKeys.SanitizeTypedText(command);
        if (text.Length > 0)
        {
            pane.Type(text);
            typed = true;
        }
        return new ResumeTypeResult(reason, typed, bannerShown);
    }

    /// <summary>
    /// Ready = a new prompt marker followed by <see cref="ResumeTimings.SettleQuiet"/> of quiet (at
    /// most <see cref="ResumeTimings.SettleMax"/>), or, without markers, <see cref="ResumeTimings.SilenceFallback"/>
    /// of silence since the last output (or since the start).
    /// </summary>
    public static async Task<PromptReadyReason> WaitForPromptAsync(IResumePane pane, ResumeTimings timings, CancellationToken ct = default, long? promptBaseline = null)
    {
        var baseline = promptBaseline ?? pane.PromptCount;
        long lastOutputTicks = timings.NowMs();
        void OnOutput() => Interlocked.Exchange(ref lastOutputTicks, timings.NowMs());
        pane.OutputReceived += OnOutput;
        try
        {
            long start = timings.NowMs();
            long? promptAt = null;
            while (true)
            {
                if (ct.IsCancellationRequested)
                    return PromptReadyReason.Cancelled;

                long now = timings.NowMs();
                long quietMs = now - Interlocked.Read(ref lastOutputTicks);
                if (promptAt == null && pane.PromptCount > baseline)
                    promptAt = now;

                if (promptAt is long at)
                {
                    if (quietMs >= timings.SettleQuiet.TotalMilliseconds || now - at >= timings.SettleMax.TotalMilliseconds)
                        return PromptReadyReason.PromptMarker;
                }
                else if (quietMs >= timings.SilenceFallback.TotalMilliseconds)
                {
                    return PromptReadyReason.Silence;
                }

                if (now - start >= timings.MaxWait.TotalMilliseconds)
                    return PromptReadyReason.TimedOut;

                try { await Task.Delay(timings.Poll, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return PromptReadyReason.Cancelled; }
            }
        }
        finally
        {
            pane.OutputReceived -= OnOutput;
        }
    }
}
