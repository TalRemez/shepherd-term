using System.Text.Json;
using ShepherdTerm.Core.Services.Layouts;

namespace ShepherdTerm.Core.Services.Automation;

/// <summary>A command-palette entry as seen by <c>sterm palette list|run</c>.</summary>
public sealed record AutomationPaletteEntry(string Title, string? Category = null, string? Shortcut = null);

/// <summary>A pane of a workspace created by <c>sterm workspace create</c>.</summary>
public sealed record AutomationPane(string Id, string? Name, string SurfaceId);

/// <summary>The workspace <c>sterm workspace create</c> made: id, name and its panes in layout order.</summary>
public sealed record AutomationWorkspace(string Id, string Name, IReadOnlyList<AutomationPane> Panes);

/// <summary>What <c>sterm focus</c> selected.</summary>
public sealed record AutomationFocusResult(string WorkspaceId, string WorkspaceName, string? SurfaceId = null, string? PaneId = null);

/// <summary>One command block of a pane, as reported by <c>sterm pane text</c>.</summary>
public sealed record AutomationBlock(string Command, bool Finished, int? ExitCode);

/// <summary>
/// A pane's text (one string per line, one char per cell, scrollback first; copied under the
/// buffer lock) and its recent command blocks, for <c>sterm pane text</c>.
/// </summary>
public sealed record AutomationPaneText(IReadOnlyList<string> Lines, IReadOnlyList<AutomationBlock> Blocks, bool AtPrompt);

/// <summary>
/// The app side of the automation commands. The app implementation marshals every call onto the
/// UI thread; tests use a fake.
/// </summary>
public interface IAutomationHost
{
    IReadOnlyList<AutomationPaletteEntry> PaletteEntries();
    /// <summary>Runs the palette entry with this exact title (queued on the UI thread so a modal dialog can't block the reply). False when it's gone.</summary>
    bool RunPaletteEntry(string title);
    /// <summary>Creates and selects a workspace, from <paramref name="preset"/> when given.</summary>
    AutomationWorkspace CreateWorkspace(string? name, LayoutPreset? preset);
    /// <summary>Opens the Search-all panel with <paramref name="query"/>. False when there is no window.</summary>
    bool OpenSearchAll(string query);
    /// <summary>Selects the pane's workspace and surface and focuses the pane; null when no pane has that id.</summary>
    AutomationFocusResult? FocusPane(string paneId);
    /// <summary>Selects a workspace by name (exact, then contains) or index (1-based, else 0-based); null when not found.</summary>
    AutomationFocusResult? FocusWorkspace(string nameOrIndex);
    /// <summary>Writes already-sanitized text to the pane's terminal. False when no pane has that id.</summary>
    bool WriteToPane(string paneId, string text);
    /// <summary>A copy of the pane's text and recent command blocks; null when no pane has that id.</summary>
    AutomationPaneText? ReadPane(string paneId);
}

/// <summary>Result of <see cref="PaletteCommandMatcher.Match"/>: the title to run, or the candidates to show.</summary>
public sealed record PaletteMatch(string? Title, IReadOnlyList<string> Candidates)
{
    public bool Found => Title != null;
}

/// <summary>
/// Picks a palette entry for <c>sterm palette run "&lt;title&gt;"</c>: an exact title (case-insensitive)
/// wins, else a unique case-insensitive prefix. Otherwise no match, with the candidates (all
/// prefix matches when ambiguous, else entries containing the query, else every title).
/// </summary>
public static class PaletteCommandMatcher
{
    public static PaletteMatch Match(IEnumerable<string> titles, string? query)
    {
        var all = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
        var q = (query ?? "").Trim();
        if (q.Length == 0)
            return new PaletteMatch(null, all);

        var exact = all.Where(t => string.Equals(t, q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
            return new PaletteMatch(exact[0], []);
        if (exact.Count > 1)
            return new PaletteMatch(exact.FirstOrDefault(t => string.Equals(t, q, StringComparison.Ordinal)), exact);

        var prefix = all.Where(t => t.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefix.Count == 1)
            return new PaletteMatch(prefix[0], []);
        if (prefix.Count > 1)
            return new PaletteMatch(null, prefix);

        var contains = all.Where(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        return new PaletteMatch(null, contains.Count > 0 ? contains : all);
    }
}

/// <summary>
/// Pipe handlers for the automation CLI commands (<c>sterm workspace create --preset</c>,
/// <c>palette list|run</c>, <c>search-all</c>, <c>focus</c>, <c>send</c>): argument checks,
/// matching, sanitizing and the JSON replies. The UI work goes through <see cref="IAutomationHost"/>.
/// </summary>
public sealed class AutomationCommandHandler
{
    public const string WorkspaceCreate = "WORKSPACE.CREATE";
    public const string PaletteList = "PALETTE.LIST";
    public const string PaletteRun = "PALETTE.RUN";
    public const string SearchAllOpen = "SEARCHALL.OPEN";
    public const string Focus = "FOCUS";
    public const string PaneSend = "PANE.SEND";
    public const string PaneText = "PANE.TEXT";

    /// <summary>Enter is a separate write after this delay (agents treat text+CR in one chunk as a paste), like Teams answers.</summary>
    public static readonly TimeSpan DefaultEnterDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Longest text <c>sterm send</c> types.</summary>
    public const int MaxSendLength = 4000;

    /// <summary>Lines <c>sterm pane text</c> returns by default / at most.</summary>
    public const int DefaultTextLines = 40;
    public const int MaxTextLines = 2000;

    /// <summary>Command blocks <c>sterm pane text</c> reports (the most recent ones).</summary>
    public const int MaxTextBlocks = 20;

    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        WorkspaceCreate, PaletteList, PaletteRun, SearchAllOpen, Focus, PaneSend, PaneText,
    };

    private readonly IAutomationHost _host;
    private readonly LayoutPresetStore _presets;
    private readonly Func<TimeSpan, Task> _delay;

    public AutomationCommandHandler(IAutomationHost host, LayoutPresetStore presets, Func<TimeSpan, Task>? delay = null)
    {
        _host = host;
        _presets = presets;
        _delay = delay ?? (d => Task.Delay(d));
    }

    public TimeSpan EnterDelay { get; init; } = DefaultEnterDelay;

    public static bool Handles(string command) => Commands.Contains(command);

    public async Task<string> HandleAsync(string command, IReadOnlyDictionary<string, string> args)
    {
        try
        {
            return command switch
            {
                WorkspaceCreate => HandleWorkspaceCreate(args),
                PaletteList => HandlePaletteList(),
                PaletteRun => HandlePaletteRun(args),
                SearchAllOpen => HandleSearchAll(args),
                Focus => HandleFocus(args),
                PaneSend => await HandleSendAsync(args).ConfigureAwait(false),
                PaneText => HandlePaneText(args),
                _ => Error($"Unknown command: {command}"),
            };
        }
        catch (Exception ex)
        {
            return Error($"{command} failed: {ex.Message}");
        }
    }

    private string HandleWorkspaceCreate(IReadOnlyDictionary<string, string> args)
    {
        var name = Value(args, "name");
        LayoutPreset? preset = null;
        var presetName = Value(args, "preset");
        if (presetName != null)
        {
            var all = _presets.All();
            preset = all.FirstOrDefault(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = $"Layout preset not found: {presetName}",
                    candidates = all.Select(p => p.Name).ToList(),
                });
            }
        }

        var ws = _host.CreateWorkspace(name, preset);
        return JsonSerializer.Serialize(new
        {
            ok = true,
            id = ws.Id,
            name = ws.Name,
            preset = preset?.Name,
            paneIds = ws.Panes.Select(p => p.Id).ToList(),
            panes = ws.Panes.Select(p => new { id = p.Id, name = p.Name, surfaceId = p.SurfaceId }).ToList(),
        });
    }

    private string HandlePaletteList()
    {
        var entries = _host.PaletteEntries();
        return JsonSerializer.Serialize(new
        {
            ok = true,
            commands = entries.Select(e => new { title = e.Title, category = e.Category, shortcut = e.Shortcut }).ToList(),
        });
    }

    private string HandlePaletteRun(IReadOnlyDictionary<string, string> args)
    {
        var query = Value(args, "title");
        var titles = _host.PaletteEntries().Select(e => e.Title).ToList();
        if (query == null)
            return JsonSerializer.Serialize(new { ok = false, error = "Missing command title", candidates = titles });

        var match = PaletteCommandMatcher.Match(titles, query);
        if (!match.Found)
        {
            var reason = match.Candidates.Count > 0 && match.Candidates.All(c => c.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                ? $"Ambiguous command: {query}"
                : $"No palette command matches: {query}";
            return JsonSerializer.Serialize(new { ok = false, error = reason, candidates = match.Candidates });
        }

        if (!_host.RunPaletteEntry(match.Title!))
            return JsonSerializer.Serialize(new { ok = false, error = $"Palette command unavailable: {match.Title}", candidates = titles });
        return JsonSerializer.Serialize(new { ok = true, ran = match.Title });
    }

    private string HandleSearchAll(IReadOnlyDictionary<string, string> args)
    {
        // One line only: the panel's query box is single-line.
        var query = (Value(args, "query") ?? "").ReplaceLineEndings(" ");
        if (!_host.OpenSearchAll(query))
            return Error("Search all panes is not available (no main window).");
        return JsonSerializer.Serialize(new { ok = true, query });
    }

    private string HandleFocus(IReadOnlyDictionary<string, string> args)
    {
        var paneId = Value(args, "paneId");
        var workspace = Value(args, "workspace");
        if (paneId == null && workspace == null)
            return Error("Usage: sterm focus --pane <id> | --workspace <name|index>");

        var result = paneId != null ? _host.FocusPane(paneId) : _host.FocusWorkspace(workspace!);
        if (result == null)
            return Error(paneId != null ? $"Pane id not found: {paneId}" : $"Workspace not found: {workspace}");
        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceId = result.WorkspaceId,
            workspaceName = result.WorkspaceName,
            surfaceId = result.SurfaceId,
            paneId = result.PaneId,
        });
    }

    private async Task<string> HandleSendAsync(IReadOnlyDictionary<string, string> args)
    {
        var paneId = Value(args, "paneId");
        if (paneId == null)
            return Error("Usage: sterm send --pane <id> --text <text> [--enter]");

        var enter = IsTrue(args.GetValueOrDefault("enter"));
        var text = SanitizeSendText(args.GetValueOrDefault("text"));
        if (text.Length == 0 && !enter)
            return Error("Nothing to send: give --text and/or --enter.");

        if (text.Length > 0 && !_host.WriteToPane(paneId, text))
            return Error($"Pane id not found: {paneId}");
        if (enter)
        {
            if (text.Length > 0)
                await _delay(EnterDelay).ConfigureAwait(false);
            if (!_host.WriteToPane(paneId, "\r"))
                return Error($"Pane id not found: {paneId}");
        }
        return JsonSerializer.Serialize(new { ok = true, paneId, chars = text.Length, enter });
    }

    /// <summary>
    /// <c>sterm pane text --pane &lt;id&gt; [--last N]</c>: the last N non-blank-trailing lines of the
    /// pane (trailing spaces trimmed, wide-character placeholders dropped), its recent command blocks
    /// and whether the shell is at a prompt. Read-only; lets scripts wait for output or a finished
    /// command instead of sleeping.
    /// </summary>
    private string HandlePaneText(IReadOnlyDictionary<string, string> args)
    {
        var paneId = Value(args, "paneId");
        if (paneId == null)
            return Error("Usage: sterm pane text --pane <id> [--last N]");
        var last = DefaultTextLines;
        if (Value(args, "last") is { } lastRaw)
        {
            if (!int.TryParse(lastRaw, out last) || last < 1)
                return Error("--last must be a positive number of lines.");
            last = Math.Min(last, MaxTextLines);
        }

        var pane = _host.ReadPane(paneId);
        if (pane == null)
            return Error($"Pane id not found: {paneId}");
        return JsonSerializer.Serialize(new
        {
            ok = true,
            paneId,
            atPrompt = pane.AtPrompt,
            lines = TailLines(pane.Lines, last),
            blocks = pane.Blocks.TakeLast(MaxTextBlocks)
                .Select(b => new { command = b.Command, finished = b.Finished, exitCode = b.ExitCode })
                .ToList(),
        });
    }

    /// <summary>The last <paramref name="count"/> lines after dropping trailing blank lines; each line's trailing spaces trimmed.</summary>
    public static IReadOnlyList<string> TailLines(IReadOnlyList<string> lines, int count)
    {
        var end = lines.Count;
        while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1]))
            end--;
        var start = Math.Max(0, end - count);
        var result = new List<string>(end - start);
        for (var i = start; i < end; i++)
            result.Add(lines[i].Replace(ShepherdTerm.Core.Terminal.UrlDetector.WideContinuation.ToString(), "", StringComparison.Ordinal).TrimEnd());
        return result;
    }

    /// <summary>
    /// Same rules as Teams answers (<see cref="TeamsAnswerKeys.SanitizeTypedText"/>): no control
    /// characters (no smuggled ESC/Ctrl sequences), newlines become spaces; capped at <see cref="MaxSendLength"/>.
    /// </summary>
    public static string SanitizeSendText(string? text)
    {
        var clean = TeamsAnswerKeys.SanitizeTypedText(text);
        return clean.Length > MaxSendLength ? clean[..MaxSendLength] : clean;
    }

    private static string? Value(IReadOnlyDictionary<string, string> args, string key) =>
        args.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    private static bool IsTrue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";

    private static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message });
}
