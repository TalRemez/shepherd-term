using System.Collections;
using System.Text;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// Environment variables Shepherd Term sets in every shell it starts, so <c>sterm notify</c>/<c>sterm ask</c>
/// (e.g. from a Claude Code hook) can say which pane they come from.
/// </summary>
public static class StermPaneEnvironment
{
    public const string PaneIdVariable = "STERM_PANE_ID";
    public const string SurfaceIdVariable = "STERM_SURFACE_ID";
    public const string WorkspaceIdVariable = "STERM_WORKSPACE_ID";

    /// <summary>
    /// Formerly cmux: the same ids under the cmux-era names, set too for one release so hooks and
    /// scripts written for cmux (and an old <c>cmux.exe</c>) still find their pane. Readers take the
    /// <c>STERM_*</c> name first (<see cref="Config.ShepherdInstance.ReadVariable"/>).
    /// </summary>
    public const string LegacyPaneIdVariable = "CMUX_PANE_ID";
    public const string LegacySurfaceIdVariable = "CMUX_SURFACE_ID";
    public const string LegacyWorkspaceIdVariable = "CMUX_WORKSPACE_ID";

    /// <summary>
    /// Terminal identity, so CLIs (Claude Code, git, ripgrep, Python Rich, …) enable full color.
    /// Without these, many tools assume a basic console and drop to few or no colors.
    /// Same set as other modern Windows terminals (e.g. WezTerm).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> TerminalIdentity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["COLORTERM"] = "truecolor",
        ["TERM"] = "xterm-256color",
        ["TERM_PROGRAM"] = "ShepherdTerm",
    };

    /// <summary>
    /// The variables for one pane (empty ids are left out), plus <paramref name="instance"/>'s
    /// (<see cref="Config.ShepherdInstance.ShellEnvironment"/>: STERM_INSTANCE / STERM_PIPE_TAG / STERM_HOME
    /// of a separate instance, so <c>sterm.exe</c> in the pane talks to it; empty for the default).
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
        if (!string.IsNullOrEmpty(paneId)) env[PaneIdVariable] = env[LegacyPaneIdVariable] = paneId;
        if (!string.IsNullOrEmpty(surfaceId)) env[SurfaceIdVariable] = env[LegacySurfaceIdVariable] = surfaceId;
        if (!string.IsNullOrEmpty(workspaceId)) env[WorkspaceIdVariable] = env[LegacyWorkspaceIdVariable] = workspaceId;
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
    /// When Shepherd Term itself was started from inside a Claude Code session (e.g. by an agent running the
    /// installer), that session's private variables would leak into every shell: agents there then
    /// think they're a child session (no transcript saving) and see the tool environment's
    /// <c>NO_COLOR=1</c>, which turns all colors off. Shells in Shepherd Term are new, independent sessions.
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
    /// Inherited variables a pseudo terminal must not pass on: <c>COLUMNS</c>/<c>LINES</c> from the
    /// terminal that started the daemon would override the pty's real size in many programs.
    /// </summary>
    private static readonly string[] UnixDroppedVariables = ["COLUMNS", "LINES"];

    /// <summary>
    /// The environment (<c>NAME=value</c> entries) for a shell in a Unix pseudo terminal: the current
    /// environment (names are case-sensitive there) minus a parent agent session
    /// (<see cref="RemoveParentAgentSession"/>) and <c>COLUMNS</c>/<c>LINES</c>, then
    /// <see cref="StermPaneEnvironment.TerminalIdentity"/> (<c>TERM=xterm-256color</c>,
    /// <c>COLORTERM=truecolor</c>, always: a daemon started by launchd/systemd has no TERM), then
    /// <paramref name="overrides"/> (pane ids, instance), exactly as on Windows.
    /// </summary>
    public static List<string> BuildUnixEnvironment(IReadOnlyDictionary<string, string>? overrides, IDictionary? current = null)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in current ?? Environment.GetEnvironmentVariables())
        {
            var name = entry.Key?.ToString();
            if (string.IsNullOrEmpty(name) || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
                continue;
            merged[name] = (entry.Value?.ToString() ?? "").Replace("\0", "", StringComparison.Ordinal);
        }
        RemoveParentAgentSession(merged);
        foreach (var name in UnixDroppedVariables)
            merged.Remove(name);

        foreach (var (name, value) in StermPaneEnvironment.TerminalIdentity)
            merged[name] = value;
        if (overrides != null)
        {
            foreach (var (name, value) in overrides)
            {
                if (string.IsNullOrEmpty(name) || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
                    continue;
                merged[name] = (value ?? "").Replace("\0", "", StringComparison.Ordinal);
            }
        }
        return merged.Select(kv => kv.Key + "=" + kv.Value).ToList();
    }

    /// <summary>A lookup over <c>NAME=value</c> entries (exact, case-sensitive names).</summary>
    public static Func<string, string?> Lookup(IReadOnlyList<string> entries)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var eq = entry.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
                map[entry[..eq]] = entry[(eq + 1)..];
        }
        return name => map.TryGetValue(name, out var value) ? value : null;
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
