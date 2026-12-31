using System.Text.Json;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Automation;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.ViewModels;

// The CLI pipe (sterm …): same commands and JSON as the WPF app (MainViewModel.HandlePipeCommand).
public partial class MainViewModel
{
    private AutomationCommandHandler? _automation;
    private NamedPipeServer? _pipe;

    /// <summary>Command palette entries (title, category, shortcut, action); set by the window.</summary>
    public Func<IReadOnlyList<PaletteEntry>>? PaletteItemsProvider { get; set; }

    /// <summary>Opens the Search-all panel with a query; set by the window. False = not available.</summary>
    public Func<string, bool>? SearchAllOpener { get; set; }

    private AutomationCommandHandler Automation =>
        _automation ??= new AutomationCommandHandler(new AutomationHost(this), LayoutPresets);

    /// <summary>Starts serving the instance's app pipe (after the window exists).</summary>
    public void StartPipeServer()
    {
        if (_pipe != null) return;
        _pipe = new NamedPipeServer(AppServices.Instance.Name) { OnCommand = HandlePipeCommand };
        _pipe.Start();
    }

    public void StopPipeServer()
    {
        _pipe?.Dispose();
        _pipe = null;
    }

    private async Task<string> HandlePipeCommand(string command, Dictionary<string, string> args)
    {
        // Automation commands marshal their own UI work (sterm send waits between text and Enter).
        if (AutomationCommandHandler.Handles(command))
            return await Automation.HandleAsync(command, args);

        return await Dispatcher.UIThread.InvokeAsync(() => command switch
        {
            "NOTIFY" => HandleNotifyCommand(args),
            "PANE.STATE" => PaneActivityHub.HandleStateCommand(args),
            AgentHook.PipeCommand => PaneActivityHub.HandleHookCommand(args),
            "WORKSPACE.LIST" => HandleWorkspaceList(),
            "WORKSPACE.SELECT" => HandleWorkspaceSelect(args),
            "SURFACE.CREATE" => HandleSurfaceCreate(),
            "SURFACE.SELECT" => HandleSurfaceSelect(args),
            "SPLIT.RIGHT" => HandleSplit(SplitDirection.Vertical),
            "SPLIT.DOWN" => HandleSplit(SplitDirection.Horizontal),
            "PANE.LIST" => HandlePaneList(args),
            "PANE.FOCUS" => HandlePaneFocus(args),
            "PANE.WRITE" => HandlePaneWrite(args),
            "PANE.READ" => HandlePaneRead(args),
            "STATUS" => HandleStatus(),
            _ => JsonSerializer.Serialize(new { error = $"Unknown command: {command}" }),
        });
    }

    private string HandleNotifyCommand(Dictionary<string, string> args)
    {
        var title = args.GetValueOrDefault("title", "Terminal");
        var body = args.GetValueOrDefault("body", "");
        var subtitle = args.GetValueOrDefault("subtitle");
        var ask = string.Equals(args.GetValueOrDefault("ask"), "true", StringComparison.OrdinalIgnoreCase);
        var options = TeamsCardBuilder.ParseOptions(args.GetValueOrDefault("options"));
        var menu = TeamsCardBuilder.ParseOptions(args.GetValueOrDefault("menu"));

        // STERM_PANE_ID (set in every shell) ties the call to the pane it ran in.
        string? workspaceId = null, surfaceId = null, paneId = null;
        if (args.TryGetValue("paneId", out var envPane) && !string.IsNullOrWhiteSpace(envPane))
        {
            foreach (var ws in Workspaces)
            {
                var surface = ws.Surfaces.FirstOrDefault(s => s.GetSession(envPane) != null);
                if (surface == null) continue;
                (workspaceId, surfaceId, paneId) = (ws.Workspace.Id, surface.Surface.Id, envPane);
                break;
            }
        }
        if (paneId == null)
        {
            workspaceId = SelectedWorkspace?.Workspace.Id ?? "";
            var surface = SelectedWorkspace?.SelectedSurface;
            surfaceId = surface?.Surface.Id ?? "";
            if (ask)
                paneId = surface?.FocusedPaneId; // a question needs a pane to answer into
        }

        Notifications.AddNotification(workspaceId!, surfaceId!, paneId, title, subtitle, body,
            NotificationSource.Cli, options, ask, menu,
            update: string.Equals(args.GetValueOrDefault("update"), "true", StringComparison.OrdinalIgnoreCase));
        return JsonSerializer.Serialize(new { ok = true, paneId });
    }

    private string HandleWorkspaceList() => JsonSerializer.Serialize(Workspaces.Select(w => new
    {
        id = w.Workspace.Id,
        name = w.Workspace.Name,
        selected = w == SelectedWorkspace,
        surfaces = w.Surfaces.Count,
    }));

    private string HandleWorkspaceSelect(Dictionary<string, string> args)
    {
        if (args.TryGetValue("index", out var indexStr) && int.TryParse(indexStr, out int index)
            && TryResolveCollectionIndex(index, Workspaces.Count, out var resolved))
        {
            SelectWorkspace(resolved);
            return Ok();
        }
        if (args.TryGetValue("id", out var id) && Workspaces.FirstOrDefault(w => w.Workspace.Id == id) is { } byId)
        {
            SelectedWorkspace = byId;
            return Ok();
        }
        if (args.TryGetValue("name", out var name)
            && (Workspaces.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? Workspaces.FirstOrDefault(w => w.Name.Contains(name, StringComparison.OrdinalIgnoreCase))) is { } byName)
        {
            SelectedWorkspace = byName;
            return Ok();
        }
        return JsonSerializer.Serialize(new { error = "Workspace not found" });
    }

    private static string Ok() => JsonSerializer.Serialize(new { ok = true });

    private string HandleSurfaceCreate()
    {
        SelectedWorkspace?.CreateNewSurface();
        return Ok();
    }

    private string HandleSurfaceSelect(Dictionary<string, string> args)
    {
        if (!TryResolveWorkspace(args, out var workspace, out var error)
            || !TryResolveSurface(workspace, args, out var surface, out error))
            return JsonSerializer.Serialize(new { error });
        SelectedWorkspace = workspace;
        workspace.SelectedSurface = surface;
        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceId = workspace.Workspace.Id,
            workspaceName = workspace.Name,
            surfaceId = surface.Surface.Id,
            surfaceName = surface.Name,
        });
    }

    private string HandleSplit(SplitDirection direction)
    {
        SelectedWorkspace?.SelectedSurface?.SplitFocused(direction);
        return Ok();
    }

    private string HandlePaneList(Dictionary<string, string> args)
    {
        if (!TryResolveWorkspace(args, out var workspace, out var error)
            || !TryResolveSurface(workspace, args, out var surface, out error))
            return JsonSerializer.Serialize(new { error });
        var panes = surface.PaneIds.Select((paneId, idx) =>
        {
            surface.Surface.PaneCustomNames.TryGetValue(paneId, out var customName);
            return new
            {
                index = idx + 1,
                id = paneId,
                name = string.IsNullOrWhiteSpace(customName) ? $"Pane {idx + 1}" : customName,
                customName = customName ?? "",
                focused = string.Equals(surface.FocusedPaneId, paneId, StringComparison.Ordinal),
                workingDirectory = surface.GetSession(paneId)?.WorkingDirectory ?? "",
                activity = surface.GetPaneActivity(paneId).State.ToString(),
                agentSession = surface.GetAgentSession(paneId),
            };
        }).ToList();
        return JsonSerializer.Serialize(new
        {
            workspace = new { id = workspace.Workspace.Id, name = workspace.Name },
            surface = new { id = surface.Surface.Id, name = surface.Name },
            panes,
        });
    }

    private string HandlePaneFocus(Dictionary<string, string> args)
    {
        if (!TryResolveWorkspace(args, out var workspace, out var error)
            || !TryResolveSurface(workspace, args, out var surface, out error)
            || !TryResolvePaneId(surface, args, out var paneId, out var paneIndex, out var paneName, out error))
            return JsonSerializer.Serialize(new { error });
        SelectedWorkspace = workspace;
        workspace.SelectedSurface = surface;
        surface.FocusPane(paneId);
        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceId = workspace.Workspace.Id,
            workspaceName = workspace.Name,
            surfaceId = surface.Surface.Id,
            surfaceName = surface.Name,
            paneId,
            paneIndex,
            paneName,
        });
    }

    private string HandlePaneWrite(Dictionary<string, string> args)
    {
        var text = args.TryGetValue("text", out var requestedText) ? requestedText ?? "" : "";
        if (!TryResolveWorkspace(args, out var workspace, out var error)
            || !TryResolveSurface(workspace, args, out var surface, out error)
            || !TryResolvePaneId(surface, args, out var paneId, out var paneIndex, out var paneName, out error))
            return JsonSerializer.Serialize(new { error });
        var session = surface.GetSession(paneId);
        if (session == null)
            return JsonSerializer.Serialize(new { error = $"Pane session not found: {paneId}" });

        bool submit = args.TryGetValue("submit", out var submitRaw) && bool.TryParse(submitRaw, out var parsed) && parsed;
        if (submit)
            text = text.TrimEnd('\r', '\n');
        if (!submit && string.IsNullOrWhiteSpace(text))
            return JsonSerializer.Serialize(new { error = "Missing required argument: text" });
        var submitKey = args.TryGetValue("submitKey", out var submitKeyRaw) ? submitKeyRaw ?? "" : "auto";
        if (!string.IsNullOrEmpty(text))
            session.Write(text);
        if (submit)
        {
            var seq = ResolveSubmitSequence(submitKey);
            if (seq.Length > 0)
                session.Write(seq);
            if (!string.IsNullOrWhiteSpace(text))
                surface.RegisterCommandSubmission(paneId, text);
        }
        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceId = workspace.Workspace.Id,
            workspaceName = workspace.Name,
            surfaceId = surface.Surface.Id,
            surfaceName = surface.Name,
            paneId,
            paneIndex,
            paneName,
            submit,
            submitKey,
            bytes = text.Length,
        });
    }

    private string HandlePaneRead(Dictionary<string, string> args)
    {
        if (!TryResolveWorkspace(args, out var workspace, out var error)
            || !TryResolveSurface(workspace, args, out var surface, out error)
            || !TryResolvePaneId(surface, args, out var paneId, out var paneIndex, out var paneName, out error))
            return JsonSerializer.Serialize(new { error });
        var session = surface.GetSession(paneId);
        if (session == null)
            return JsonSerializer.Serialize(new { error = $"Pane session not found: {paneId}" });
        int lines = args.TryGetValue("lines", out var lr) && int.TryParse(lr, out var pl) ? Math.Clamp(pl, 1, 5000) : 80;
        int maxChars = args.TryGetValue("maxChars", out var cr) && int.TryParse(cr, out var pc) ? Math.Clamp(pc, 512, 200000) : 20000;
        var tail = TailLines(session.Buffer.ExportPlainText(maxScrollbackLines: 20000), lines);
        if (tail.Length > maxChars)
            tail = "..." + tail[^maxChars..];
        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceId = workspace.Workspace.Id,
            workspaceName = workspace.Name,
            surfaceId = surface.Surface.Id,
            surfaceName = surface.Name,
            paneId,
            paneIndex,
            paneName,
            lines,
            maxChars,
            text = tail,
        });
    }

    private string HandleStatus() => JsonSerializer.Serialize(new
    {
        version = SemVersion.CurrentText,
        // Which instance answered (null = the default one) and its process.
        instance = AppServices.Instance.Name,
        pid = Environment.ProcessId,
        workspaces = Workspaces.Count,
        selectedWorkspace = SelectedWorkspace?.Workspace.Id,
        unreadNotifications = TotalUnreadCount,
        frontend = "avalonia",
    });

    private bool TryResolveWorkspace(Dictionary<string, string> args, out WorkspaceViewModel workspace, out string error)
    {
        workspace = null!;
        error = "";
        var fallback = SelectedWorkspace ?? Workspaces.FirstOrDefault();
        if (fallback == null)
        {
            error = "No workspace available.";
            return false;
        }
        workspace = fallback;
        if (args.TryGetValue("workspaceId", out var wid) && !string.IsNullOrWhiteSpace(wid))
        {
            var byId = Workspaces.FirstOrDefault(w => string.Equals(w.Workspace.Id, wid, StringComparison.Ordinal));
            if (byId == null) { error = $"Workspace id not found: {wid}"; return false; }
            workspace = byId;
            return true;
        }
        if (args.TryGetValue("workspaceName", out var wname) && !string.IsNullOrWhiteSpace(wname))
        {
            var byName = Workspaces.FirstOrDefault(w => string.Equals(w.Name, wname, StringComparison.OrdinalIgnoreCase))
                ?? Workspaces.FirstOrDefault(w => w.Name.Contains(wname, StringComparison.OrdinalIgnoreCase));
            if (byName == null) { error = $"Workspace name not found: {wname}"; return false; }
            workspace = byName;
            return true;
        }
        if (args.TryGetValue("workspaceIndex", out var wir) && int.TryParse(wir, out var wi))
        {
            if (!TryResolveCollectionIndex(wi, Workspaces.Count, out var r)) { error = $"Workspace index out of range: {wi}"; return false; }
            workspace = Workspaces[r];
        }
        return true;
    }

    private static bool TryResolveSurface(WorkspaceViewModel workspace, Dictionary<string, string> args, out SurfaceViewModel surface, out string error)
    {
        surface = null!;
        error = "";
        var fallback = workspace.SelectedSurface ?? workspace.Surfaces.FirstOrDefault();
        if (fallback == null)
        {
            error = "No surface available in workspace.";
            return false;
        }
        surface = fallback;
        if (args.TryGetValue("surfaceId", out var sid) && !string.IsNullOrWhiteSpace(sid))
        {
            var byId = workspace.Surfaces.FirstOrDefault(s => string.Equals(s.Surface.Id, sid, StringComparison.Ordinal));
            if (byId == null) { error = $"Surface id not found: {sid}"; return false; }
            surface = byId;
            return true;
        }
        if (args.TryGetValue("surfaceName", out var sname) && !string.IsNullOrWhiteSpace(sname))
        {
            var byName = workspace.Surfaces.FirstOrDefault(s => string.Equals(s.Name, sname, StringComparison.OrdinalIgnoreCase))
                ?? workspace.Surfaces.FirstOrDefault(s => s.Name.Contains(sname, StringComparison.OrdinalIgnoreCase));
            if (byName == null) { error = $"Surface name not found: {sname}"; return false; }
            surface = byName;
            return true;
        }
        if (args.TryGetValue("surfaceIndex", out var sir) && int.TryParse(sir, out var si))
        {
            if (!TryResolveCollectionIndex(si, workspace.Surfaces.Count, out var r)) { error = $"Surface index out of range: {si}"; return false; }
            surface = workspace.Surfaces[r];
        }
        return true;
    }

    private static bool TryResolvePaneId(SurfaceViewModel surface, Dictionary<string, string> args,
        out string paneId, out int paneIndex, out string paneName, out string error)
    {
        paneId = "";
        paneIndex = -1;
        paneName = "";
        error = "";
        var panes = surface.PaneIds.Select((id, idx) =>
        {
            surface.Surface.PaneCustomNames.TryGetValue(id, out var custom);
            return (Id: id, Index: idx + 1, Name: string.IsNullOrWhiteSpace(custom) ? $"Pane {idx + 1}" : custom!, Custom: custom ?? "");
        }).ToList();
        if (panes.Count == 0)
        {
            error = "No panes available in surface.";
            return false;
        }

        string? target;
        if (args.TryGetValue("paneId", out var rid) && !string.IsNullOrWhiteSpace(rid))
        {
            target = panes.FirstOrDefault(p => string.Equals(p.Id, rid, StringComparison.Ordinal)).Id;
            if (target == null) { error = $"Pane id not found: {rid}"; return false; }
        }
        else if (args.TryGetValue("paneName", out var rname) && !string.IsNullOrWhiteSpace(rname))
        {
            target = panes.FirstOrDefault(p => string.Equals(p.Custom, rname, StringComparison.OrdinalIgnoreCase)).Id
                ?? panes.FirstOrDefault(p => string.Equals(p.Name, rname, StringComparison.OrdinalIgnoreCase)).Id;
            if (target == null) { error = $"Pane name not found: {rname}"; return false; }
        }
        else if (args.TryGetValue("paneIndex", out var pir) && int.TryParse(pir, out var pi))
        {
            if (!TryResolveCollectionIndex(pi, panes.Count, out var r)) { error = $"Pane index out of range: {pi}"; return false; }
            target = panes[r].Id;
        }
        else
        {
            target = !string.IsNullOrWhiteSpace(surface.FocusedPaneId)
                ? panes.FirstOrDefault(p => string.Equals(p.Id, surface.FocusedPaneId, StringComparison.Ordinal)).Id
                : null;
            target ??= panes[0].Id;
        }
        var pane = panes.First(p => string.Equals(p.Id, target, StringComparison.Ordinal));
        (paneId, paneIndex, paneName) = (pane.Id, pane.Index, pane.Name);
        return true;
    }

    private static bool TryResolveCollectionIndex(int requested, int count, out int zeroBased)
    {
        zeroBased = -1;
        if (count <= 0) return false;
        if (requested >= 1 && requested <= count) { zeroBased = requested - 1; return true; }
        if (requested >= 0 && requested < count) { zeroBased = requested; return true; }
        return false;
    }

    private static string TailLines(string? text, int lines)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var split = text.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        return string.Join("\n", split.TakeLast(Math.Max(1, lines))).TrimEnd();
    }

    private static string ResolveSubmitSequence(string? submitKey) => (submitKey ?? "auto").Trim().ToLowerInvariant() switch
    {
        "auto" or "" or "enter" or "cr" or "ctrl+m" => "\r",
        "linefeed" or "lf" or "ctrl+j" => "\n",
        "crlf" => "\r\n",
        "none" => "",
        _ => "\r",
    };
}

/// <summary>A command palette entry (also listed/run by <c>sterm palette</c>).</summary>
public sealed record PaletteEntry(string Label, string? Category, string? Shortcut, Action Execute);

/// <summary>
/// <see cref="IAutomationHost"/> over the live view models (port of the WPF AutomationHost). Every
/// call runs on the UI thread; palette entries come from the window.
/// </summary>
public sealed class AutomationHost(MainViewModel viewModel) : IAutomationHost
{
    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(4);

    public IReadOnlyList<AutomationPaletteEntry> PaletteEntries() => OnUi(() =>
        (IReadOnlyList<AutomationPaletteEntry>)(viewModel.PaletteItemsProvider?.Invoke() ?? [])
            .Select(i => new AutomationPaletteEntry(i.Label, i.Category, i.Shortcut)).ToList()) ?? [];

    public bool RunPaletteEntry(string title) => OnUi(() =>
    {
        var item = (viewModel.PaletteItemsProvider?.Invoke() ?? []).FirstOrDefault(i => string.Equals(i.Label, title, StringComparison.Ordinal));
        if (item == null)
            return false;
        // Queued, not run inline: an entry that opens a dialog must not hold the CLI's reply.
        Dispatcher.UIThread.Post(() =>
        {
            try { item.Execute(); }
            catch (Exception ex) { AppServices.Log($"[Automation] palette '{title}' failed: {ex.GetType().Name}"); }
        });
        return true;
    });

    public AutomationWorkspace CreateWorkspace(string? name, LayoutPreset? preset) => OnUi(() =>
    {
        WorkspaceViewModel ws;
        if (preset != null)
            ws = viewModel.CreateWorkspaceFromPreset(preset);
        else
        {
            viewModel.CreateNewWorkspace();
            ws = viewModel.Workspaces[^1];
        }
        if (!string.IsNullOrWhiteSpace(name))
            ws.Name = name.Trim();
        var panes = ws.Surfaces.SelectMany(s => s.PaneIds.Select(id =>
        {
            s.Surface.PaneCustomNames.TryGetValue(id, out var paneName);
            return new AutomationPane(id, paneName, s.Surface.Id);
        })).ToList();
        return new AutomationWorkspace(ws.Workspace.Id, ws.Name, panes);
    }) ?? throw new InvalidOperationException("The UI did not respond.");

    public bool OpenSearchAll(string query) => OnUi(() => viewModel.SearchAllOpener?.Invoke(query) ?? false);

    public AutomationFocusResult? FocusPane(string paneId) => OnUi(() =>
    {
        foreach (var ws in viewModel.Workspaces)
        {
            var surface = ws.Surfaces.FirstOrDefault(s => s.PaneIds.Contains(paneId, StringComparer.Ordinal));
            if (surface == null) continue;
            viewModel.SelectedWorkspace = ws;
            ws.SelectedSurface = surface;
            surface.FocusPane(paneId);
            return new AutomationFocusResult(ws.Workspace.Id, ws.Name, surface.Surface.Id, paneId);
        }
        return null;
    });

    public AutomationFocusResult? FocusWorkspace(string nameOrIndex) => OnUi(() =>
    {
        var list = viewModel.Workspaces;
        WorkspaceViewModel? ws = null;
        if (int.TryParse(nameOrIndex, out var index))
        {
            if (index >= 1 && index <= list.Count) ws = list[index - 1];
            else if (index == 0 && list.Count > 0) ws = list[0];
        }
        ws ??= list.FirstOrDefault(w => string.Equals(w.Workspace.Id, nameOrIndex, StringComparison.Ordinal))
            ?? list.FirstOrDefault(w => string.Equals(w.Name, nameOrIndex, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(w => w.Name.Contains(nameOrIndex, StringComparison.OrdinalIgnoreCase));
        if (ws == null) return null;
        viewModel.SelectedWorkspace = ws;
        return new AutomationFocusResult(ws.Workspace.Id, ws.Name, ws.SelectedSurface?.Surface.Id, ws.SelectedSurface?.FocusedPaneId);
    });

    public bool WriteToPane(string paneId, string text) => OnUi(() =>
    {
        foreach (var ws in viewModel.Workspaces)
            foreach (var surface in ws.Surfaces)
                if (surface.GetSession(paneId) is { } session)
                {
                    session.Write(text);
                    return true;
                }
        return false;
    });

    public AutomationPaneText? ReadPane(string paneId)
    {
        var session = OnUi(() => viewModel.Workspaces.SelectMany(w => w.Surfaces).Select(s => s.GetSession(paneId)).FirstOrDefault(s => s != null));
        if (session == null)
            return null;
        // Copies under the buffer lock, off the UI thread; no per-line work under the lock (AGENTS.md).
        var text = session.Buffer.CopyText();
        List<AutomationBlock> blocks;
        bool atPrompt;
        lock (session.SyncRoot)
        {
            blocks = session.Blocks.Blocks
                .Skip(Math.Max(0, session.Blocks.Blocks.Count - AutomationCommandHandler.MaxTextBlocks))
                .Select(b => new AutomationBlock(b.Command, b.IsFinished, b.ExitCode))
                .ToList();
            atPrompt = session.Blocks.IsAtPrompt;
        }
        return new AutomationPaneText(text.Lines, blocks, atPrompt);
    }

    private static T? OnUi<T>(Func<T?> func) =>
        Dispatcher.UIThread.CheckAccess() ? func() : Dispatcher.UIThread.InvokeAsync(func).GetTask().WaitAsync(InvokeTimeout).GetAwaiter().GetResult();
}
