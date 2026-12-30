using System.Collections;
using System.Text;

namespace Cmux.Core.Terminal;

/// <summary>
/// Environment variables cmux sets in every shell it starts, so <c>cmux notify</c>/<c>cmux ask</c>
/// (e.g. from a Claude Code hook) can say which pane they come from.
/// </summary>
public static class CmuxPaneEnvironment
{
    public const string PaneIdVariable = "CMUX_PANE_ID";
    public const string SurfaceIdVariable = "CMUX_SURFACE_ID";
    public const string WorkspaceIdVariable = "CMUX_WORKSPACE_ID";

    /// <summary>
    /// Terminal identity, so CLIs (Claude Code, git, ripgrep, Python Rich, …) enable full color.
    /// Without these, many tools assume a basic console and drop to few or no colors.
    /// Same set as other modern Windows terminals (e.g. WezTerm).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> TerminalIdentity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["COLORTERM"] = "truecolor",
        ["TERM"] = "xterm-256color",
        ["TERM_PROGRAM"] = "cmux",
    };

    /// <summary>
    /// The variables for one pane (empty ids are left out), plus <paramref name="instance"/>'s
    /// (<see cref="Config.CmuxInstance.ShellEnvironment"/>: CMUX_INSTANCE / CMUX_PIPE_TAG / CMUX_HOME
    /// of a separate instance, so <c>cmux.exe</c> in the pane talks to it; empty for the default).
    /// </summary>
    public static Dictionary<string, string> For(string? workspaceId, string? surfaceId, string? paneId,
        IReadOnlyDictionary<string, string>? instance = null)
    {
        var env = new Dictionary<string, string>(TerminalIdentity, StringComparer.OrdinalIgnoreCase);
        if (instance != null)
        {
            foreach (var (name, value) in instance)
                env[name] = value;
        }
        if (!string.IsNullOrEmpty(paneId)) env[PaneIdVariable] = paneId;
        if (!string.IsNullOrEmpty(surfaceId)) env[SurfaceIdVariable] = surfaceId;
        if (!string.IsNullOrEmpty(workspaceId)) env[WorkspaceIdVariable] = workspaceId;
        return env;
    }
}

/// <summary>
/// Builds and parses Windows Unicode environment blocks (<c>NAME=value\0...\0\0</c>) for
/// <c>CreateProcess(CREATE_UNICODE_ENVIRONMENT)</c>.
/// </summary>
public static class ProcessEnvironment
{
    /// <summary>
    /// The current process environment with <paramref name="overrides"/> applied (names are
    /// case-insensitive on Windows; an override replaces an inherited variable).
    /// </summary>
    public static SortedDictionary<string, string> Merge(IDictionary? current, IReadOnlyDictionary<string, string>? overrides)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (current != null)
        {
            foreach (DictionaryEntry entry in current)
            {
                var name = entry.Key?.ToString();
                if (string.IsNullOrEmpty(name) || name.Contains('=', StringComparison.Ordinal) && !name.StartsWith('='))
                    continue;
                merged[name] = entry.Value?.ToString() ?? "";
            }
            RemoveParentAgentSession(merged);
        }

        if (overrides != null)
        {
            foreach (var (name, value) in overrides)
            {
                if (string.IsNullOrEmpty(name) || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
                    continue;
                merged[name] = (value ?? "").Replace("\0", "", StringComparison.Ordinal);
            }
        }
        return merged;
    }

    /// <summary>
    /// When cmux itself was started from inside a Claude Code session (e.g. by an agent running the
    /// installer), that session's private variables would leak into every shell: agents there then
    /// think they're a child session (no transcript saving) and see the tool environment's
    /// <c>NO_COLOR=1</c>, which turns all colors off. Shells in cmux are new, independent sessions.
    /// </summary>
    internal static void RemoveParentAgentSession(IDictionary<string, string> env)
    {
        if (!env.ContainsKey("CLAUDECODE") && !env.Keys.Any(k => k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)))
            return;

        foreach (var name in env.Keys.ToList())
        {
            if (name.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase)
                || name.Equals("CLAUDE_PID", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)
                // Set by the agent's tool environment, not by the user, when it comes with the markers above.
                || name.Equals("NO_COLOR", StringComparison.OrdinalIgnoreCase))
            {
                env.Remove(name);
            }
        }
    }

    /// <summary>
    /// The block CreateProcess expects: sorted (case-insensitively, as Windows requires)
    /// <c>NAME=value</c> strings, each NUL-terminated, plus a final NUL.
    /// </summary>
    public static string BuildBlock(IReadOnlyDictionary<string, string>? overrides, IDictionary? current = null)
    {
        var merged = Merge(current ?? Environment.GetEnvironmentVariables(), overrides);
        var sb = new StringBuilder();
        foreach (var (name, value) in merged)
            sb.Append(name).Append('=').Append(value).Append('\0');
        if (merged.Count == 0)
            sb.Append('\0');
        sb.Append('\0');
        return sb.ToString();
    }

    /// <summary>Parses a block built by <see cref="BuildBlock"/> (or read from a process).</summary>
    public static Dictionary<string, string> ParseBlock(string block)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in block.Split('\0'))
        {
            if (entry.Length == 0)
                continue;
            // Hidden per-drive variables ("=C:=C:\dir") start with '='; their name ends at the second '='.
            var eq = entry.IndexOf('=', 1);
            if (eq <= 0)
                continue;
            result[entry[..eq]] = entry[(eq + 1)..];
        }
        return result;
    }
}
