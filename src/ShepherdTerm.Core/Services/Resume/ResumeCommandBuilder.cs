using System.Text.RegularExpressions;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services.Resume;

/// <summary>The "Restore &amp; resume" settings in one immutable bundle.</summary>
public sealed record ResumeOptions
{
    public const string DefaultClaudeResume = "claude --resume {sessionId}";
    public const string DefaultClaudeContinue = "claude --continue";
    public const string DefaultCodexResume = "codex resume {sessionId}";
    public const string DefaultCodexLast = "codex resume --last";

    public bool PreTypeCommands { get; init; } = true;
    public bool ShowBanner { get; init; } = true;
    public ResumeSkipPermissionsMode SkipPermissions { get; init; } = ResumeSkipPermissionsMode.SameAsStarted;
    public string ClaudeResumeTemplate { get; init; } = DefaultClaudeResume;
    public string ClaudeContinueTemplate { get; init; } = DefaultClaudeContinue;
    public string CodexResumeTemplate { get; init; } = DefaultCodexResume;
    public string CodexLastTemplate { get; init; } = DefaultCodexLast;

    public static ResumeOptions FromSettings(ShepherdSettings s) => new()
    {
        PreTypeCommands = s.ResumePreTypeCommands,
        ShowBanner = s.ResumeShowBanner,
        SkipPermissions = Enum.IsDefined(s.ResumeSkipPermissions) ? s.ResumeSkipPermissions : ResumeSkipPermissionsMode.SameAsStarted,
        ClaudeResumeTemplate = s.ResumeClaudeCommand ?? "",
        ClaudeContinueTemplate = s.ResumeClaudeContinueCommand ?? "",
        CodexResumeTemplate = s.ResumeCodexCommand ?? "",
        CodexLastTemplate = s.ResumeCodexLastCommand ?? "",
    };
}

/// <summary>
/// Builds the command Shepherd Term pre-types (never runs) to resume a pane's agent:
/// <c>claude --resume &lt;id&gt;</c> / <c>claude --continue</c> / <c>codex resume &lt;id&gt;</c> /
/// <c>codex resume --last</c>, from configurable templates. <c>{sessionId}</c> is replaced by the
/// session id; the skip-permissions flag goes where <c>{flags}</c> is, else at the end, so it is
/// always visible before the user presses Enter.
/// </summary>
public static partial class ResumeCommandBuilder
{
    public const string SessionIdPlaceholder = "{sessionId}";
    public const string FlagsPlaceholder = "{flags}";

    /// <summary>The resume command, or null when the agent is unknown.</summary>
    public static string? Build(AgentSessionInfo? info, ResumeOptions options)
    {
        if (info == null)
            return null;

        var sessionId = SafeSessionId(info.SessionId);
        string template;
        string flag;
        switch (info.Agent?.Trim().ToLowerInvariant())
        {
            case AgentSessionInfo.Claude:
                template = sessionId != null
                    ? Or(options.ClaudeResumeTemplate, ResumeOptions.DefaultClaudeResume)
                    : Or(options.ClaudeContinueTemplate, ResumeOptions.DefaultClaudeContinue);
                flag = AgentCommandLine.ClaudeSkipFlag;
                break;
            case AgentSessionInfo.Codex:
                template = sessionId != null
                    ? Or(options.CodexResumeTemplate, ResumeOptions.DefaultCodexResume)
                    : Or(options.CodexLastTemplate, ResumeOptions.DefaultCodexLast);
                flag = AgentCommandLine.CodexSkipFlag;
                break;
            default:
                return null;
        }

        // A template that needs an id we don't have can't be used.
        if (sessionId == null && template.Contains(SessionIdPlaceholder, StringComparison.Ordinal))
            return null;

        var command = template.Replace(SessionIdPlaceholder, sessionId ?? "", StringComparison.Ordinal);
        var flags = WantsSkipPermissions(info, options.SkipPermissions) ? flag : "";
        command = command.Contains(FlagsPlaceholder, StringComparison.Ordinal)
            ? command.Replace(FlagsPlaceholder, flags, StringComparison.Ordinal)
            : flags.Length > 0 && !command.Contains(flag, StringComparison.Ordinal) ? command + " " + flags : command;

        var sanitized = TeamsAnswerKeys.SanitizeTypedText(command);
        return sanitized.Length == 0 ? null : sanitized;
    }

    public static bool WantsSkipPermissions(AgentSessionInfo info, ResumeSkipPermissionsMode mode) => mode switch
    {
        ResumeSkipPermissionsMode.Always => true,
        ResumeSkipPermissionsMode.Never => false,
        _ => AgentCommandLine.HasSkipPermissions(info),
    };

    /// <summary>The session id if it is safe to type (letters, digits, '.', '_', '-'), else null.</summary>
    public static string? SafeSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        var trimmed = sessionId.Trim();
        return SafeIdRegex().IsMatch(trimmed) ? trimmed : null;
    }

    private static string Or(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeIdRegex();
}

/// <summary>The one-line notice shown in a pane whose previous shell is gone.</summary>
public static class RestoreBanner
{
    public const string Prefix = "↻ Shepherd Term restarted — previous session ended";

    public static string AgentLabel(string? agent) => agent?.ToLowerInvariant() switch
    {
        AgentSessionInfo.Claude => "Claude Code",
        AgentSessionInfo.Codex => "Codex",
        _ => agent ?? "agent",
    };

    /// <summary>"3f2a91c0…" for display and logs; null stays null.</summary>
    public static string? ShortId(string? sessionId)
    {
        var safe = ResumeCommandBuilder.SafeSessionId(sessionId);
        if (safe == null) return null;
        return safe.Length <= 8 ? safe : safe[..8] + "…";
    }

    /// <param name="agent">The pane's agent, or null when none was running.</param>
    /// <param name="command">The resume command (null when none could be built).</param>
    /// <param name="cwd">The folder the pane was restored to.</param>
    /// <param name="preTyped">The command is waiting at the prompt (else the banner names it).</param>
    public static string Text(AgentSessionInfo? agent, string? command, string? cwd, bool preTyped)
    {
        var where = string.IsNullOrWhiteSpace(cwd) ? "" : " in " + cwd;
        if (agent == null || command == null)
        {
            return string.IsNullOrWhiteSpace(cwd)
                ? Prefix + "; restored the pane; no agent was running."
                : Prefix + "; restored folder " + cwd + "; no agent was running.";
        }

        var label = AgentLabel(agent.Agent);
        var shortId = ShortId(agent.SessionId);
        var what = shortId != null ? $"{label} (session {shortId})" : $"{label}'s last session";
        var verb = shortId != null ? "resume" : "continue";
        bool skip = command.Contains(AgentCommandLine.ClaudeSkipFlag, StringComparison.Ordinal)
                    || command.Contains(AgentCommandLine.CodexSkipFlag, StringComparison.Ordinal);
        var skipNote = skip ? " (permission prompts skipped)" : "";

        return preTyped
            ? $"{Prefix}. Press Enter to {verb} {what}{where}{skipNote}"
            : $"{Prefix}. {what} was running{where}; to {verb} it, run: {command}";
    }
}
