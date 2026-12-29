using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cmux.Core.Services;

/// <summary>Display names of a live pane.</summary>
public sealed record TeamsPaneInfo(string? WorkspaceName, string? PaneTitle);

/// <summary>The app side: finds live panes and types into them. Implementations must be thread-safe.</summary>
public interface ITeamsInboundPaneHost
{
    /// <summary>The pane's names if it still exists, else null.</summary>
    TeamsPaneInfo? FindPane(TeamsPaneRef pane);

    /// <summary>Writes input bytes to the pane's session (as if typed). False if the pane is gone.</summary>
    bool Write(TeamsPaneRef pane, byte[] data);

    /// <summary>The pane's visible screen lines (top to bottom), or null if the pane is gone.</summary>
    IReadOnlyList<string>? ReadScreen(TeamsPaneRef pane);
}

public enum TeamsInboundOutcome
{
    Routed,
    ScreenSent,
    StatusSent,
    Paired,
    /// <summary>Not for us (bot/self posts, duplicates, system events). Moved to processed/.</summary>
    Ignored,
    /// <summary>Refused (security or syntax). Moved to rejected/.</summary>
    Rejected,
}

public sealed record TeamsInboundDecision(
    TeamsInboundOutcome Outcome,
    string Reason,
    string? Code = null,
    TeamsPaneRef? Pane = null)
{
    public bool IsRejected => Outcome == TeamsInboundOutcome.Rejected;
}

/// <summary>
/// Decides what to do with one inbound Teams message and does it. Security checks run before
/// anything else; text is only ever typed into a pane, never executed by cmux. Never throws.
/// </summary>
public sealed partial class TeamsInboundProcessor
{
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(10);
    public const int PairingCodeLength = 6;
    public const int MaxPairingAttempts = 5;
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeyDelay = TimeSpan.FromMilliseconds(60);

    private readonly TeamsInboundStateStore _store;
    private readonly TeamsReplyCodeRegistry _codes;
    private readonly ITeamsInboundPaneHost _host;
    private readonly Func<JsonObject, CancellationToken, Task> _sendCard;
    private readonly Func<TeamsInboundOptions> _options;
    private readonly TeamsInboundLog _log;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _statusLock = new();
    private string _lastStatus = "No replies received yet";

    public TeamsInboundProcessor(
        TeamsInboundStateStore store,
        TeamsReplyCodeRegistry codes,
        ITeamsInboundPaneHost host,
        Func<JsonObject, CancellationToken, Task> sendCard,
        Func<TeamsInboundOptions> options,
        TeamsInboundLog log,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _store = store;
        _codes = codes;
        _host = host;
        _sendCard = sendCard;
        _options = options;
        _log = log;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    /// <summary>"Last: ✅ #K7Q routed 14:03" / "Last: rejected (no code) 14:05".</summary>
    public string LastStatus
    {
        get { lock (_statusLock) return _lastStatus; }
    }

    public event Action<string>? StatusChanged;

    /// <summary>Creates a fresh one-time pairing code (valid for <see cref="PairingCodeLifetime"/>).</summary>
    public string CreatePairingCode()
    {
        var code = _codes.Generate(PairingCodeLength);
        _store.Update(s => s.PendingPairing = new TeamsPendingPairing { Code = code, ExpiresAt = _utcNow() + PairingCodeLifetime });
        _log.Write("PAIRING code issued");
        return code;
    }

    public void Unpair()
    {
        _store.Update(s =>
        {
            s.Pairing = null;
            s.PendingPairing = null;
        });
        _log.Write("UNPAIRED");
    }

    public TeamsInboundPairing? Pairing => _store.Read(s => s.Pairing is { } p ? p with { } : null);

    public TeamsPendingPairing? PendingPairing => _store.Read(s =>
        s.PendingPairing is { } p && p.ExpiresAt > _utcNow() ? p with { } : null);

    /// <summary>Handles one message. <paramref name="source"/> (file name) is only used in the log.</summary>
    public async Task<TeamsInboundDecision> HandleAsync(TeamsInboundMessage message, string? source = null, CancellationToken cancellationToken = default)
    {
        TeamsInboundDecision decision;
        try
        {
            decision = await DecideAndActAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            decision = new(TeamsInboundOutcome.Rejected, $"internal error ({ex.GetType().Name})");
        }

        Log(decision, message, source);
        UpdateStatus(decision);
        return decision;
    }

    private async Task<TeamsInboundDecision> DecideAndActAsync(TeamsInboundMessage msg, CancellationToken ct)
    {
        var options = _options();
        if (!options.Enabled)
            return Reject("inbound disabled");

        // Dedupe first (and record before acting): a message is acted on at most once.
        if (!string.IsNullOrEmpty(msg.Id) && !_store.TryMarkSeen(msg.Id))
            return Ignore("duplicate message id");

        if (msg.MessageType != null && !msg.MessageType.Equals("message", StringComparison.OrdinalIgnoreCase))
            return Ignore($"messageType {Short(msg.MessageType, 30)}");

        // Our own webhook posts come back through the flow as a bot/flow sender.
        if (msg.SenderKind == TeamsSenderKind.Application)
            return Ignore("non-user sender (bot/flow)");
        if (msg.SenderKind != TeamsSenderKind.User || string.IsNullOrWhiteSpace(msg.SenderId))
            return Reject("no user sender");
        if (LooksLikeOwnCard(msg.ExplicitText) || (msg.HasCardAttachment && msg.ExplicitText.Length == 0))
            return Ignore("loop protection (cmux card text)");

        if (msg.ExplicitText.Length > options.MaxMessageLength)
            return Reject($"too long ({msg.ExplicitText.Length} > {options.MaxMessageLength})");

        var now = _utcNow();
        if (msg.CreatedAt is { } created)
        {
            if (now - created > options.MaxMessageAge)
                return Reject($"too old ({(int)(now - created).TotalMinutes} min)");
            if (created - now > MaxClockSkew)
                return Reject("timestamp in the future");
        }
        else
        {
            return Reject("no timestamp");
        }

        var explicitText = options.NormalizePunctuation ? TeamsInboundCommands.NormalizePunctuation(msg.ExplicitText) : msg.ExplicitText;
        var quotedText = options.NormalizePunctuation ? TeamsInboundCommands.NormalizePunctuation(msg.QuotedText) : msg.QuotedText;

        // ── Pairing ──
        var pairMatch = PairRegex().Match(explicitText);
        if (pairMatch.Success)
            return await HandlePairingAsync(msg, pairMatch.Groups[1].Value, ct).ConfigureAwait(false);

        var pairing = Pairing;
        if (pairing == null)
            return Reject("not paired");
        if (!string.Equals(msg.SenderId, pairing.UserId, StringComparison.OrdinalIgnoreCase))
            return Reject("sender is not the paired user");
        if (!string.IsNullOrEmpty(pairing.ChatId) && !string.Equals(msg.ChatId, pairing.ChatId, StringComparison.Ordinal))
            return Reject("message is not from the paired chat");

        // ── From here on the sender is trusted: rejections get a help card. ──
        var keyword = explicitText.Trim().TrimEnd('.', '!', '?').Trim().ToLowerInvariant();
        if (keyword is "status" or "cmux status" or "help" or "cmux help"
            && TeamsReplyCodeRegistry.FindCodeTokens(explicitText).Count == 0)
        {
            if (keyword.EndsWith("help", StringComparison.Ordinal))
            {
                await SendAsync(TeamsInboundCards.Help("Here is how to reply.", _codes.GetActive()), ct).ConfigureAwait(false);
                return new(TeamsInboundOutcome.StatusSent, "help");
            }
            await SendAsync(TeamsInboundCards.Status(_codes.GetActive()), ct).ConfigureAwait(false);
            return new(TeamsInboundOutcome.StatusSent, "status");
        }

        // ── Correlation: an explicitly typed code wins over one in the quoted card ──
        var explicitCodes = TeamsReplyCodeRegistry.FindCodeTokens(explicitText);
        var quotedCodes = TeamsReplyCodeRegistry.FindCodeTokens(quotedText);
        var activeExplicit = explicitCodes.Select(_codes.FindActive).OfType<TeamsReplyCodeEntry>().ToList();
        var activeQuoted = quotedCodes.Select(_codes.FindActive).OfType<TeamsReplyCodeEntry>().ToList();

        TeamsReplyCodeEntry entry;
        bool codeTyped;
        if (activeExplicit.Count > 1)
            return await RejectWithHelpAsync($"Several codes in one message ({string.Join(", ", activeExplicit.Select(e => "#" + e.Code))}); send one reply per code.", "multiple codes", ct).ConfigureAwait(false);
        if (activeExplicit.Count == 1)
        {
            entry = activeExplicit[0];
            codeTyped = true;
        }
        else if (activeQuoted.Count > 1)
        {
            return await RejectWithHelpAsync("The quoted text contains several codes; type the code you mean.", "multiple quoted codes", ct).ConfigureAwait(false);
        }
        else if (activeQuoted.Count == 1)
        {
            entry = activeQuoted[0];
            codeTyped = false;
        }
        else
        {
            var stale = explicitCodes.Concat(quotedCodes).Select(_codes.Find).OfType<TeamsReplyCodeEntry>().FirstOrDefault();
            if (stale != null)
                return await RejectWithHelpAsync($"#{stale.Code} has expired or was replaced by a newer code.", "expired code", ct, stale.Code).ConfigureAwait(false);
            return await RejectWithHelpAsync("No reply code found. Start your reply with the code shown on the card.", "no code", ct).ConfigureAwait(false);
        }

        var pane = entry.Pane;
        var info = _host.FindPane(pane);
        if (info == null)
            return await RejectWithHelpAsync($"The pane for #{entry.Code} ({TeamsInboundCards.PaneLabel(entry.WorkspaceName, entry.PaneTitle)}) no longer exists.", "pane closed", ct, entry.Code).ConfigureAwait(false);

        var commandText = codeTyped ? TeamsReplyCodeRegistry.RemoveCodeToken(explicitText, entry.Code) : explicitText;
        var command = TeamsInboundCommands.Parse(commandText);
        var wsName = info.WorkspaceName ?? entry.WorkspaceName;
        var paneTitle = info.PaneTitle ?? entry.PaneTitle;

        switch (command.Kind)
        {
            case TeamsInboundCommandKind.Empty:
            case TeamsInboundCommandKind.Invalid:
                return await RejectWithHelpAsync($"#{entry.Code}: {command.Error}.", command.Kind == TeamsInboundCommandKind.Empty ? "empty reply" : "invalid command", ct, entry.Code).ConfigureAwait(false);

            case TeamsInboundCommandKind.Screen:
            {
                if (!options.AllowScreen)
                    return await RejectWithHelpAsync("!screen is turned off in cmux Settings (Allow screen replies).", "screen disabled", ct, entry.Code).ConfigureAwait(false);
                var lines = _host.ReadScreen(pane);
                if (lines == null)
                    return await RejectWithHelpAsync($"The pane for #{entry.Code} no longer exists.", "pane closed", ct, entry.Code).ConfigureAwait(false);
                await SendAsync(TeamsInboundCards.Screen(entry.Code, wsName, paneTitle, TeamsInboundCommands.PrepareScreen(lines)), ct).ConfigureAwait(false);
                return new(TeamsInboundOutcome.ScreenSent, "screen", entry.Code, pane);
            }

            case TeamsInboundCommandKind.Keys:
            {
                for (var i = 0; i < command.Keys.Count; i++)
                {
                    if (i > 0)
                        await _delay(KeyDelay, ct).ConfigureAwait(false);
                    if (!_host.Write(pane, TeamsInboundCommands.KeyBytes(command.Keys[i])))
                        return Reject("write failed (pane gone)", entry.Code, pane);
                }
                var described = string.Join(" ", command.Keys.Select(k => "!" + k));
                return await CompleteAsync(entry, pane, wsName, paneTitle, described, options, ct).ConfigureAwait(false);
            }

            default:
            {
                var text = TeamsInboundCommands.SanitizeTypedText(command.Text);
                if (text.Length == 0)
                    return await RejectWithHelpAsync($"#{entry.Code}: nothing to send after the code.", "empty reply", ct, entry.Code).ConfigureAwait(false);
                if (!_host.Write(pane, Encoding.UTF8.GetBytes(text)))
                    return Reject("write failed (pane gone)", entry.Code, pane);
                // Separate Enter: TUIs (Claude Code, Codex) treat text+CR in one chunk as a paste.
                await _delay(options.EnterDelay, ct).ConfigureAwait(false);
                if (!_host.Write(pane, TeamsInboundCommands.KeyBytes("enter")))
                    return Reject("write failed (pane gone)", entry.Code, pane);
                return await CompleteAsync(entry, pane, wsName, paneTitle, text, options, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<TeamsInboundDecision> CompleteAsync(
        TeamsReplyCodeEntry entry, TeamsPaneRef pane, string? wsName, string? paneTitle,
        string described, TeamsInboundOptions options, CancellationToken ct)
    {
        _codes.MarkAnswered(entry.Code, options.RequireRecentNotification ? null : options.CodeLifetime);
        await SendAsync(TeamsInboundCards.Confirmation(entry.Code, wsName, paneTitle, described), ct).ConfigureAwait(false);
        return new(TeamsInboundOutcome.Routed, "routed", entry.Code, pane);
    }

    private async Task<TeamsInboundDecision> HandlePairingAsync(TeamsInboundMessage msg, string code, CancellationToken ct)
    {
        var now = _utcNow();
        var result = _store.Update(s =>
        {
            var pending = s.PendingPairing;
            if (pending == null || pending.ExpiresAt <= now)
            {
                s.PendingPairing = null;
                return "no pairing code active";
            }
            if (!string.Equals(pending.Code, code.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                pending.FailedAttempts++;
                if (pending.FailedAttempts >= MaxPairingAttempts)
                    s.PendingPairing = null;
                return "wrong pairing code";
            }

            s.Pairing = new TeamsInboundPairing
            {
                UserId = msg.SenderId!,
                DisplayName = msg.SenderName,
                ChatId = msg.ChatId,
                PairedAt = now,
            };
            s.PendingPairing = null;
            return null;
        });

        if (result != null)
            return Reject(result);

        await SendAsync(TeamsInboundCards.Paired(msg.SenderName), ct).ConfigureAwait(false);
        return new(TeamsInboundOutcome.Paired, msg.ChatId == null ? "paired (no chatId in messages; sender check only)" : "paired");
    }

    private async Task<TeamsInboundDecision> RejectWithHelpAsync(string helpReason, string logReason, CancellationToken ct, string? code = null)
    {
        await SendAsync(TeamsInboundCards.Help(helpReason, _codes.GetActive()), ct).ConfigureAwait(false);
        return new(TeamsInboundOutcome.Rejected, logReason, code);
    }

    private async Task SendAsync(JsonObject card, CancellationToken ct)
    {
        try { await _sendCard(card, ct).ConfigureAwait(false); }
        catch { /* reply cards are best effort */ }
    }

    /// <summary>Text of cards cmux itself posts (in case a flow maps a bot post as a user message).</summary>
    public static bool LooksLikeOwnCard(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        return text.Contains("cmux •", StringComparison.Ordinal)
            || text.Contains("Reply with #", StringComparison.Ordinal)
            || text.Contains("cmux: reply not delivered", StringComparison.Ordinal)
            || text.StartsWith("✅ #", StringComparison.Ordinal)
            || text.StartsWith("✅ cmux paired", StringComparison.Ordinal);
    }

    private static TeamsInboundDecision Reject(string reason, string? code = null, TeamsPaneRef? pane = null) =>
        new(TeamsInboundOutcome.Rejected, reason, code, pane);

    private static TeamsInboundDecision Ignore(string reason) => new(TeamsInboundOutcome.Ignored, reason);

    private void Log(TeamsInboundDecision d, TeamsInboundMessage msg, string? source)
    {
        var pairing = Pairing;
        var sender = msg.SenderKind != TeamsSenderKind.User ? msg.SenderKind.ToString().ToLowerInvariant()
            : pairing != null && string.Equals(msg.SenderId, pairing.UserId, StringComparison.OrdinalIgnoreCase) ? "paired-user"
            : "other-user";
        var sb = new StringBuilder();
        sb.Append(d.Outcome.ToString().ToUpperInvariant()).Append(" reason=\"").Append(d.Reason).Append('"');
        if (d.Code != null) sb.Append(" code=#").Append(d.Code);
        if (d.Pane != null) sb.Append(" pane=").Append(d.Pane.PaneId);
        sb.Append(" sender=").Append(sender);
        sb.Append(" len=").Append(msg.ExplicitText.Length);
        if (!string.IsNullOrEmpty(msg.Id)) sb.Append(" msg=").Append(Short(msg.Id, 24));
        if (!string.IsNullOrEmpty(source)) sb.Append(" file=").Append(Short(Path.GetFileName(source), 80));
        _log.Write(sb.ToString());
    }

    private void UpdateStatus(TeamsInboundDecision d)
    {
        // Our own echoed cards are "ignored" all the time; don't let them hide the last real event.
        if (d.Outcome == TeamsInboundOutcome.Ignored)
            return;
        var time = _utcNow().ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        var status = d.Outcome switch
        {
            TeamsInboundOutcome.Routed => $"Last: ✅ #{d.Code} routed {time}",
            TeamsInboundOutcome.ScreenSent => $"Last: #{d.Code} screen sent {time}",
            TeamsInboundOutcome.StatusSent => $"Last: {d.Reason} sent {time}",
            TeamsInboundOutcome.Paired => $"Last: paired {time}",
            _ => $"Last: rejected ({d.Reason}) {time}",
        };
        lock (_statusLock) _lastStatus = status;
        try { StatusChanged?.Invoke(status); } catch { }
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max];

    [GeneratedRegex(@"^\s*(?:cmux\s+)?pair\s+([A-Za-z0-9]{4,12})\s*[.!]?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PairRegex();
}
