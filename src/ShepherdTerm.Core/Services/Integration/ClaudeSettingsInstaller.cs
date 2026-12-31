using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShepherdTerm.Core.Services.Integration;

/// <summary>How far Shepherd Term's hooks are installed in Claude Code's settings.json.</summary>
public enum ClaudeHookState
{
    /// <summary>No sterm hook and no other command mentioning sterm or cmux.</summary>
    NotInstalled,
    /// <summary>All five events have a sterm hook for this sterm.exe, async.</summary>
    Installed,
    /// <summary>Shepherd Term hooks for this sterm.exe, but not for every event or not async: Repair.</summary>
    Partial,
    /// <summary>Shepherd Term hooks that run another sterm.exe (old install, dev build) or the cmux-era cmux.exe: Repair.</summary>
    DifferentPath,
    /// <summary>A hook command mentions sterm (or cmux) but isn't <c>sterm hook</c> (the user's own): left alone.</summary>
    Custom,
    /// <summary>settings.json isn't valid JSON (or has an unexpected shape): nothing will be written.</summary>
    Unreadable,
}

/// <summary>What <see cref="ClaudeSettingsInstaller.GetStatus"/> found.</summary>
public sealed record ClaudeIntegrationStatus(
    ClaudeHookState State,
    int InstalledEvents,
    string? OtherPath,
    bool TerminalBell,
    bool FileExists,
    string? Error = null)
{
    /// <summary>Install / Repair would change something.</summary>
    public bool CanRepair => State is ClaudeHookState.Partial or ClaudeHookState.DifferentPath;

    /// <summary>One status line (<paramref name="ascii"/> for consoles without UTF-8).</summary>
    public string Describe(bool ascii = false) => State switch
    {
        ClaudeHookState.Installed => $"Hooks installed {(ascii ? "(ok)" : "✓")} ({ClaudeSettingsInstaller.Events.Count} events, async)",
        ClaudeHookState.NotInstalled => "Not installed",
        ClaudeHookState.Partial => $"Partly installed ({InstalledEvents} of {ClaudeSettingsInstaller.Events.Count} events async): Repair to fix",
        ClaudeHookState.DifferentPath => $"Installed, but pointing at a different sterm.exe ({OtherPath}): Repair to fix",
        ClaudeHookState.Custom => "Custom hook found (a hook command mentions sterm or cmux but isn't \"sterm hook\"; left as is)",
        _ => $"Can't read Claude Code settings: {Error}",
    };
}

/// <summary>
/// Installs Shepherd Term's Claude Code hooks into <c>~/.claude/settings.json</c>: one async
/// <c>"&lt;sterm.exe&gt;" hook --agent claude</c> command for each of <see cref="Events"/>, plus the
/// optional <c>"preferredNotifChannel": "terminal_bell"</c>.
/// <para>
/// Never breaks the user's file: it is parsed as a <see cref="JsonNode"/> (unknown keys, other
/// events' hooks and other matchers' hooks are kept as they are), invalid JSON is refused without
/// writing, comments / trailing commas are accepted on read (plain JSON is written back), a
/// <c>settings.json.sterm-bak-&lt;timestamp&gt;</c> backup is made before every write, the write is
/// atomic (temp + rename), and installing twice changes nothing.
/// </para>
/// Only Shepherd Term's own entries are touched: a hook whose command contains <c>sterm.exe" hook</c>,
/// <c>sterm.exe hook</c> or <c>sterm hook</c>, or the cmux-era <c>cmux.exe" hook</c> /
/// <c>cmux.exe hook</c> / <c>cmux hook</c> (replaced by the sterm hook, never kept next to it).
/// </summary>
public sealed class ClaudeSettingsInstaller(string settingsPath, Func<DateTime>? now = null)
{
    /// <summary>
    /// The hook events Shepherd Term needs. Only these: every hook is a sterm.exe process start (~0.8 s), so
    /// per-tool events (PreToolUse / PostToolUse) would cost a process per tool call for little gain.
    /// </summary>
    public static IReadOnlyList<string> Events { get; } = ["SessionStart", "UserPromptSubmit", "Notification", "Stop", "SessionEnd"];

    public const string NotifChannelKey = "preferredNotifChannel";
    public const string TerminalBellChannel = "terminal_bell";

    /// <summary>Seconds Claude Code waits for the hook (it's async, so this never blocks the agent).</summary>
    public const int HookTimeoutSeconds = 10;

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };
    private static readonly JsonDocumentOptions LenientOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Keep paths and non-ASCII text readable (no \u0022 / \u00e9 escapes) in a file people edit by hand.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);

    public string SettingsPath { get; } = settingsPath;

    /// <summary>Claude Code's user settings: <c>%CLAUDE_CONFIG_DIR%\settings.json</c> or <c>~/.claude/settings.json</c>.</summary>
    public static string DefaultSettingsPath(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var configDir = environment("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(configDir))
            return Path.Combine(configDir.Trim(), "settings.json");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");
    }

    /// <summary>The hook command for <paramref name="stermExePath"/>: <c>"C:/…/sterm.exe" hook --agent claude</c>.</summary>
    public static string HookCommand(string stermExePath) => $"\"{IntegrationFile.NormalizeExePath(stermExePath)}\" hook --agent claude";

    /// <summary>The hook entry Shepherd Term writes for each event.</summary>
    public static JsonObject HookEntry(string stermExePath) => new()
    {
        ["type"] = "command",
        ["command"] = HookCommand(stermExePath),
        ["async"] = true,
        ["timeout"] = HookTimeoutSeconds,
    };

    /// <summary>
    /// Is this one of Shepherd Term's hook commands (any sterm.exe), or one cmux installed before the
    /// rename (<see cref="IsLegacyHookCommand"/>)? Both are "ours": Install replaces a cmux entry with
    /// the sterm one instead of adding a second hook, and Remove removes both.
    /// </summary>
    public static bool IsStermHookCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        var c = command.Replace('\\', '/');
        return c.Contains("sterm.exe\" hook", StringComparison.OrdinalIgnoreCase)
            || c.Contains("sterm.exe hook", StringComparison.OrdinalIgnoreCase)
            || c.Contains("sterm hook", StringComparison.OrdinalIgnoreCase)
            // macOS/Linux: the quoted app host has no extension ("/…/MacOS/sterm" hook).
            || c.Contains("/sterm\" hook", StringComparison.OrdinalIgnoreCase)
            || c.TrimStart().StartsWith("\"sterm\" hook", StringComparison.OrdinalIgnoreCase)
            || IsLegacyHookCommand(command);
    }

    /// <summary>A hook written by cmux (Shepherd Term's former name): <c>"…/cmux.exe" hook</c> or <c>cmux hook</c>.</summary>
    public static bool IsLegacyHookCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        var c = command.Replace('\\', '/');
        return c.Contains("cmux.exe\" hook", StringComparison.OrdinalIgnoreCase)
            || c.Contains("cmux.exe hook", StringComparison.OrdinalIgnoreCase)
            || c.Contains("cmux hook", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The program a hook command runs: the quoted first token, or the first word.</summary>
    public static string? CommandProgram(string? command)
    {
        var c = command?.Trim();
        if (string.IsNullOrEmpty(c))
            return null;
        if (c[0] == '"')
        {
            var end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : null;
        }
        var space = c.IndexOfAny([' ', '\t']);
        return space < 0 ? c : c[..space];
    }

    private static string? CommandOf(JsonNode? entry) =>
        entry is JsonObject o && o["command"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool IsOurEntry(JsonNode? entry) => IsStermHookCommand(CommandOf(entry));

    private static bool IsAsync(JsonNode? entry) =>
        entry is JsonObject o && o["async"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // ── Read / write ────────────────────────────────────────────

    private sealed record Loaded(JsonObject Root, bool Exists, bool Lossy);

    /// <summary>Parses the file leniently. Null + error when it isn't a JSON object.</summary>
    private Loaded? Load(out string? error)
    {
        error = null;
        string? text;
        try
        {
            text = IntegrationFile.Read(SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
        if (text == null)
            return new Loaded(new JsonObject(NodeOptions), false, false);
        if (string.IsNullOrWhiteSpace(text))
            return new Loaded(new JsonObject(NodeOptions), true, false);

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, NodeOptions, LenientOptions);
        }
        catch (JsonException ex)
        {
            error = $"{Path.GetFileName(SettingsPath)} isn't valid JSON ({ex.Message}). Fix it first; nothing was changed.";
            return null;
        }
        if (node is not JsonObject root)
        {
            error = $"{Path.GetFileName(SettingsPath)} isn't a JSON object. Fix it first; nothing was changed.";
            return null;
        }

        var lossy = false;
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            lossy = true; // comments or trailing commas: accepted, but they won't survive a rewrite
        }
        return new Loaded(root, true, lossy);
    }

    private IntegrationResult Save(Loaded loaded, JsonObject updated, string message)
    {
        if (JsonNode.DeepEquals(loaded.Root, updated))
            return IntegrationResult.Unchanged(message);
        var json = updated.ToJsonString(WriteOptions) + Environment.NewLine;
        var backup = IntegrationFile.WriteWithBackup(SettingsPath, json, _now());
        if (loaded.Lossy)
            message += " (comments / trailing commas were dropped; the backup has them)";
        return new IntegrationResult(true, true, message, backup);
    }

    /// <summary>Runs <paramref name="change"/> on a copy of the file and saves it if it changed. Never writes on error.</summary>
    private IntegrationResult Modify(Func<JsonObject, string?> change, string message)
    {
        try
        {
            var loaded = Load(out var error);
            if (loaded == null)
                return IntegrationResult.Failed(error!);
            var updated = (JsonObject)loaded.Root.DeepClone();
            var refusal = change(updated);
            if (refusal != null)
                return IntegrationResult.Failed(refusal);
            return Save(loaded, updated, message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        {
            return IntegrationResult.Failed($"Couldn't update {SettingsPath}: {ex.Message}");
        }
    }

    // ── Status ──────────────────────────────────────────────────

    /// <summary>What's installed, judged against <paramref name="stermExePath"/> (null = any sterm.exe counts).</summary>
    public ClaudeIntegrationStatus GetStatus(string? stermExePath)
    {
        try
        {
            return GetStatusCore(stermExePath);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException)
        {
            // e.g. duplicate keys, which JsonObject only rejects when first accessed
            return new ClaudeIntegrationStatus(ClaudeHookState.Unreadable, 0, null, false, File.Exists(SettingsPath), ex.Message);
        }
    }

    private ClaudeIntegrationStatus GetStatusCore(string? stermExePath)
    {
        var loaded = Load(out var error);
        if (loaded == null)
            return new ClaudeIntegrationStatus(ClaudeHookState.Unreadable, 0, null, false, File.Exists(SettingsPath), error);

        var root = loaded.Root;
        var bell = root[NotifChannelKey] is JsonValue channel && channel.TryGetValue<string>(out var ch) && ch == TerminalBellChannel;
        if (root["hooks"] is not JsonObject hooks)
            return new ClaudeIntegrationStatus(ClaudeHookState.NotInstalled, 0, null, bell, loaded.Exists);

        var installed = 0;
        var anyOurs = false;
        var custom = false;
        string? otherPath = null;
        foreach (var (eventName, groups) in hooks)
        {
            var isOurEvent = Events.Contains(eventName);
            var eventOk = false;
            foreach (var entry in EntriesOf(groups))
            {
                var command = CommandOf(entry);
                if (!IsStermHookCommand(command))
                {
                    if (command != null && (command.Contains("sterm", StringComparison.OrdinalIgnoreCase)
                        || command.Contains("cmux", StringComparison.OrdinalIgnoreCase)))
                        custom = true;
                    continue;
                }
                anyOurs = true;
                var program = CommandProgram(command);
                // A cmux-era hook always needs Repair (it runs the old cmux.exe, or "cmux" from PATH).
                if (IsLegacyHookCommand(command) || stermExePath != null && !IntegrationFile.SamePath(program, stermExePath))
                {
                    otherPath ??= program;
                    continue;
                }
                if (isOurEvent && IsAsync(entry))
                    eventOk = true;
            }
            if (eventOk)
                installed++;
        }

        var state = installed == Events.Count && otherPath == null ? ClaudeHookState.Installed
            : otherPath != null ? ClaudeHookState.DifferentPath
            : anyOurs ? ClaudeHookState.Partial
            : custom ? ClaudeHookState.Custom
            : ClaudeHookState.NotInstalled;
        return new ClaudeIntegrationStatus(state, installed, otherPath, bell, loaded.Exists);
    }

    private static IEnumerable<JsonNode?> EntriesOf(JsonNode? groups)
    {
        if (groups is not JsonArray array)
            yield break;
        foreach (var group in array)
        {
            if (group is JsonObject g && g["hooks"] is JsonArray entries)
            {
                foreach (var entry in entries)
                    yield return entry;
            }
        }
    }

    // ── Install / Repair / Remove ───────────────────────────────

    /// <summary>
    /// Install or Repair: each of <see cref="Events"/> gets exactly one sterm hook for
    /// <paramref name="stermExePath"/> (an existing Shepherd Term entry is updated in place, duplicates
    /// removed, a missing one appended as its own group). Everything else is left as it is.
    /// </summary>
    public IntegrationResult Install(string stermExePath)
    {
        if (string.IsNullOrWhiteSpace(stermExePath))
            return IntegrationResult.Failed("sterm.exe wasn't found; install Shepherd Term first (scripts/install.ps1).");
        var entry = HookEntry(stermExePath);
        var message = $"Claude Code hooks installed ({Events.Count} events, async) for {IntegrationFile.NormalizeExePath(stermExePath)}";
        var result = Modify(root =>
        {
            if (root["hooks"] is null)
                root["hooks"] = new JsonObject();
            if (root["hooks"] is not JsonObject hooks)
                return "\"hooks\" in settings.json isn't an object; nothing was changed.";
            foreach (var eventName in Events)
            {
                if (hooks[eventName] is null)
                    hooks[eventName] = new JsonArray();
                if (hooks[eventName] is not JsonArray groups)
                    return $"\"hooks.{eventName}\" in settings.json isn't an array; nothing was changed.";
                var placed = false;
                foreach (var group in groups.ToList())
                {
                    if (group is not JsonObject g || g["hooks"] is not JsonArray entries)
                        continue;
                    var removedAny = false;
                    for (var i = entries.Count - 1; i >= 0; i--)
                    {
                        // Walk backwards so removals keep indexes valid; the earliest Shepherd Term entry is kept.
                        if (!IsOurEntry(entries[i]))
                            continue;
                        if (FirstOurIndex(groups, g, entries) == i && !placed)
                        {
                            if (!JsonNode.DeepEquals(entries[i], entry))
                                entries[i] = entry.DeepClone();
                            placed = true;
                        }
                        else
                        {
                            entries.RemoveAt(i);
                            removedAny = true;
                        }
                    }
                    if (removedAny && entries.Count == 0)
                        groups.Remove(g);
                }
                if (!placed)
                    groups.Add(new JsonObject { ["hooks"] = new JsonArray(entry.DeepClone()) });
            }
            return null;
        }, message);
        return result.Success && !result.Changed ? IntegrationResult.Unchanged("Claude Code hooks are already installed") : result;
    }

    /// <summary>Is <paramref name="entries"/>[index] the first Shepherd Term entry of the whole event (<paramref name="groups"/>)?</summary>
    private static int FirstOurIndex(JsonArray groups, JsonObject group, JsonArray entries)
    {
        foreach (var other in groups)
        {
            if (other is not JsonObject g || g["hooks"] is not JsonArray list)
                continue;
            for (var i = 0; i < list.Count; i++)
            {
                if (IsOurEntry(list[i]))
                    return ReferenceEquals(g, group) ? i : -1;
            }
        }
        return -1;
    }

    /// <summary>Removes Shepherd Term's hook entries (from every event; nothing else). Groups and events left empty by that go too.</summary>
    public IntegrationResult Remove()
    {
        var result = Modify(root =>
        {
            if (root["hooks"] is not JsonObject hooks)
                return null;
            foreach (var (eventName, node) in hooks.ToList())
            {
                if (node is not JsonArray groups)
                    continue;
                var removedAny = false;
                foreach (var group in groups.ToList())
                {
                    if (group is not JsonObject g || g["hooks"] is not JsonArray entries)
                        continue;
                    var before = entries.Count;
                    foreach (var e in entries.Where(IsOurEntry).ToList())
                        entries.Remove(e);
                    if (entries.Count == before)
                        continue;
                    removedAny = true;
                    if (entries.Count == 0)
                        groups.Remove(g);
                }
                if (removedAny && groups.Count == 0)
                    hooks.Remove(eventName);
            }
            return null;
        }, "Claude Code hooks removed");
        return result.Success && !result.Changed ? IntegrationResult.Unchanged("No Shepherd Term hooks to remove") : result;
    }

    // ── Terminal bell (preferredNotifChannel) ───────────────────

    /// <summary>
    /// Sets <c>"preferredNotifChannel": "terminal_bell"</c>, so Claude Code rings the bell when it needs
    /// the user. <paramref name="previous"/> is the value it had (null = absent) and
    /// <paramref name="remember"/> is true when it changed, so the caller can restore it later.
    /// </summary>
    public IntegrationResult EnableTerminalBell(out bool remember, out string? previous)
    {
        var had = false;
        string? old = null;
        var result = Modify(root =>
        {
            if (root[NotifChannelKey] is JsonValue v && v.TryGetValue<string>(out var s))
            {
                had = true;
                old = s;
            }
            root[NotifChannelKey] = TerminalBellChannel;
            return null;
        }, "Claude Code will ring the terminal bell when it needs you");
        remember = result.Changed;
        previous = had ? old : null;
        return result.Success && !result.Changed ? IntegrationResult.Unchanged("Claude Code already rings the terminal bell") : result;
    }

    /// <summary>
    /// Undoes <see cref="EnableTerminalBell"/>: puts back the remembered value (or removes the key when
    /// it was absent or nothing is remembered). Leaves the file alone when the user has since picked
    /// another channel.
    /// </summary>
    public IntegrationResult RestoreNotifChannel(bool remembered, string? previous)
    {
        var result = Modify(root =>
        {
            if (root[NotifChannelKey] is not JsonValue v || !v.TryGetValue<string>(out var current) || current != TerminalBellChannel)
                return null;
            if (remembered && previous != null)
                root[NotifChannelKey] = previous;
            else
                root.Remove(NotifChannelKey);
            return null;
        }, remembered && previous != null
            ? $"Claude Code's notification channel restored to \"{previous}\""
            : "Claude Code's notification channel is back to its default");
        return result.Success && !result.Changed ? IntegrationResult.Unchanged("Claude Code doesn't use the terminal bell; nothing to restore") : result;
    }
}
