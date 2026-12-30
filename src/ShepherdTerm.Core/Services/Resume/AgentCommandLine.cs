using System.Text;
using System.Text.RegularExpressions;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services.Resume;

/// <summary>What a process command line says about a coding agent: which one, its whitelisted flags, its session id.</summary>
public sealed record AgentLaunch(string Agent, string[] LaunchArgs, string? SessionId);

/// <summary>
/// Recognises Claude Code / Codex in a Windows process command line and extracts only what resume
/// needs: the agent, whitelisted permission flags and a session id that is a UUID. Everything else
/// on the command line (prompt text, paths, other options) is dropped, never stored or logged.
/// </summary>
public static partial class AgentCommandLine
{
    public const string ClaudeSkipFlag = "--dangerously-skip-permissions";
    public const string CodexSkipFlag = "--dangerously-bypass-approvals-and-sandbox";
    public const string CodexYoloFlag = "--yolo";
    public const string CodexFullAutoFlag = "--full-auto";
    public const string ClaudeBypassMode = "--permission-mode=bypassPermissions";

    private static readonly HashSet<string> ClaudePermissionModes = new(StringComparer.Ordinal)
    {
        "default", "acceptEdits", "plan", "bypassPermissions", "dontAsk",
    };

    /// <summary>Parses <paramref name="commandLine"/>; null when it isn't Claude Code or Codex.</summary>
    public static AgentLaunch? Parse(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var tokens = Tokenize(commandLine);
        for (int i = 0; i < tokens.Count; i++)
        {
            var agent = AgentOfToken(tokens[i], isExecutable: i == 0);
            if (agent == null)
                continue;
            var args = tokens.Skip(i + 1).ToList();
            return agent == AgentSessionInfo.Claude ? ParseClaude(args) : ParseCodex(args);
        }

        // npm shims run through `cmd /d /s /c ""…\claude.cmd" args"`: cmd's quoting differs from
        // CommandLineToArgvW, so parse what follows /c (minus one layer of quotes) on its own.
        if (tokens.Count > 0 && ExecutableName(tokens[0]) == "cmd")
        {
            var m = CmdCommandRegex().Match(commandLine);
            if (m.Success)
            {
                var inner = m.Groups[1].Value.Trim();
                if (inner.Length >= 2 && inner[0] == '"' && inner[^1] == '"')
                    inner = inner[1..^1];
                return Parse(inner);
            }
        }

        return null;
    }

    private static string ExecutableName(string token)
    {
        var normalized = token.Replace('\\', '/').ToLowerInvariant();
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    /// <summary>True when the launch skipped permission prompts (Claude) or approvals and the sandbox (Codex).</summary>
    public static bool HasSkipPermissions(AgentSessionInfo? info)
    {
        if (info?.LaunchArgs == null)
            return false;
        return info.Agent switch
        {
            AgentSessionInfo.Claude => info.LaunchArgs.Any(a => a is ClaudeSkipFlag or ClaudeBypassMode),
            AgentSessionInfo.Codex => info.LaunchArgs.Any(a => a is CodexSkipFlag or CodexYoloFlag),
            _ => false,
        };
    }

    /// <summary>
    /// "claude", "codex" or null for one command-line token. The executable itself may be named
    /// claude(.exe) / codex*(.exe); later tokens must be a script path of the npm package or a
    /// claude/codex shim (node cli.js, cmd /c claude.cmd, …).
    /// </summary>
    private static string? AgentOfToken(string token, bool isExecutable)
    {
        if (string.IsNullOrWhiteSpace(token) || token.StartsWith('-'))
            return null;

        var normalized = token.Replace('\\', '/').ToLowerInvariant();
        if (normalized.Contains("@anthropic-ai/claude-code", StringComparison.Ordinal))
            return AgentSessionInfo.Claude;
        if (normalized.Contains("@openai/codex", StringComparison.Ordinal))
            return AgentSessionInfo.Codex;

        // Prompt text must not count: only a token whose file name is exactly the agent's.
        var slash = normalized.LastIndexOf('/');
        var name = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        foreach (var ext in (string[])[".exe", ".cmd", ".ps1", ".js", ".mjs", ".bat"])
        {
            if (name.EndsWith(ext, StringComparison.Ordinal))
            {
                name = name[..^ext.Length];
                break;
            }
        }

        if (name == "claude")
            return AgentSessionInfo.Claude;
        if (name == "codex" || (isExecutable && name.StartsWith("codex-", StringComparison.Ordinal)))
            return AgentSessionInfo.Codex;
        return null;
    }

    private static AgentLaunch ParseClaude(List<string> args)
    {
        var flags = new List<string>();
        string? sessionId = null;
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--")
                break;
            if (a == ClaudeSkipFlag)
            {
                AddOnce(flags, ClaudeSkipFlag);
            }
            else if (a == "--permission-mode" && i + 1 < args.Count && ClaudePermissionModes.Contains(args[i + 1]))
            {
                AddOnce(flags, "--permission-mode=" + args[++i]);
            }
            else if (a.StartsWith("--permission-mode=", StringComparison.Ordinal)
                     && ClaudePermissionModes.Contains(a["--permission-mode=".Length..]))
            {
                AddOnce(flags, a);
            }
            else if (a is "--resume" or "-r" or "--session-id")
            {
                if (i + 1 < args.Count && IsUuid(args[i + 1]))
                    sessionId ??= args[++i];
            }
            else if (a.StartsWith("--resume=", StringComparison.Ordinal) || a.StartsWith("--session-id=", StringComparison.Ordinal))
            {
                var value = a[(a.IndexOf('=') + 1)..];
                if (IsUuid(value))
                    sessionId ??= value;
            }
        }
        return new AgentLaunch(AgentSessionInfo.Claude, [.. flags], sessionId);
    }

    private static AgentLaunch ParseCodex(List<string> args)
    {
        var flags = new List<string>();
        string? sessionId = null;
        bool sawPositional = false;
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--")
                break;
            if (a is CodexSkipFlag or CodexYoloFlag or CodexFullAutoFlag)
            {
                AddOnce(flags, a);
                continue;
            }
            if (a.StartsWith('-'))
                continue;
            // The first positional is either a subcommand ("resume <id>") or the prompt.
            if (!sawPositional && a == "resume" && i + 1 < args.Count && IsUuid(args[i + 1]))
                sessionId = args[++i];
            sawPositional = true;
        }
        return new AgentLaunch(AgentSessionInfo.Codex, [.. flags], sessionId);
    }

    private static void AddOnce(List<string> flags, string flag)
    {
        if (!flags.Contains(flag))
            flags.Add(flag);
    }

    public static bool IsUuid(string? s) => s != null && UuidRegex().IsMatch(s);

    /// <summary>
    /// Splits a Windows command line like <c>CommandLineToArgvW</c>: whitespace separates outside
    /// quotes, <c>""</c> inside quotes is a literal quote, 2n backslashes before a quote are n
    /// backslashes, 2n+1 are n backslashes and a literal quote.
    /// </summary>
    public static List<string> Tokenize(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false, hasToken = false;
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int count = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { count++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1) { current.Append('"'); i++; }
                }
                else
                {
                    current.Append('\\', count);
                }
                hasToken = true;
                continue;
            }
            if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i += 2;
                }
                else
                {
                    inQuotes = !inQuotes;
                    i++;
                }
                hasToken = true;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
                continue;
            }
            current.Append(c);
            hasToken = true;
            i++;
        }
        if (hasToken)
            result.Add(current.ToString());
        return result;
    }

    [GeneratedRegex(@"\s/[ck]\s+(.*)$",RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CmdCommandRegex();

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex UuidRegex();
}
