using System.Windows;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Services.Automation;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.ViewModels;

namespace ShepherdTerm.Services;

/// <summary>
/// <see cref="IAutomationHost"/> over the live view models. Every call runs on the UI thread;
/// palette entries come from the main window (<see cref="MainViewModel.PaletteItemsProvider"/>).
/// </summary>
public sealed class AutomationHost : IAutomationHost
{
    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(4);
    private readonly MainViewModel _viewModel;

    public AutomationHost(MainViewModel viewModel) => _viewModel = viewModel;

    public IReadOnlyList<AutomationPaletteEntry> PaletteEntries() => OnUi(() =>
        (IReadOnlyList<AutomationPaletteEntry>)PaletteItems()
            .Select(i => new AutomationPaletteEntry(i.Label, i.Category, i.Shortcut))
            .ToList()) ?? [];

    public bool RunPaletteEntry(string title) => OnUi(() =>
    {
        var item = PaletteItems().FirstOrDefault(i => string.Equals(i.Label, title, StringComparison.Ordinal));
        if (item?.Execute is not { } execute)
            return false;
        // Queued, not run inline: entries that open a modal dialog would hold the CLI's reply.
        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            try { execute(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Automation] palette '{title}' failed: {ex}"); }
        });
        return true;
    });

    public AutomationWorkspace CreateWorkspace(string? name, LayoutPreset? preset) => OnUi(() =>
    {
        WorkspaceViewModel ws;
        if (preset != null)
            ws = _viewModel.CreateWorkspaceFromPreset(preset);
        else
        {
            _viewModel.CreateNewWorkspace();
            ws = _viewModel.Workspaces[^1];
        }
        if (!string.IsNullOrWhiteSpace(name))
            ws.Name = name.Trim();

        var panes = ws.Surfaces
            .SelectMany(s => s.PaneIds.Select(id =>
            {
                s.Surface.PaneCustomNames.TryGetValue(id, out var paneName);
                return new AutomationPane(id, paneName, s.Surface.Id);
            }))
            .ToList();
        return new AutomationWorkspace(ws.Workspace.Id, ws.Name, panes);
    }) ?? throw new InvalidOperationException("The UI did not respond.");

    public bool OpenSearchAll(string query) => OnUi(() => _viewModel.SearchAllOpener?.Invoke(query) ?? false);

    public AutomationFocusResult? FocusPane(string paneId) => OnUi(() =>
    {
        foreach (var ws in _viewModel.Workspaces)
        {
            var surface = ws.Surfaces.FirstOrDefault(s => s.PaneIds.Contains(paneId, StringComparer.Ordinal));
            if (surface == null)
                continue;
            _viewModel.SelectedWorkspace = ws;
            ws.SelectedSurface = surface;
            surface.FocusPane(paneId);
            return new AutomationFocusResult(ws.Workspace.Id, ws.Name, surface.Surface.Id, paneId);
        }
        return null;
    });

    public AutomationFocusResult? FocusWorkspace(string nameOrIndex) => OnUi(() =>
    {
        var list = _viewModel.Workspaces;
        WorkspaceViewModel? ws = null;
        if (int.TryParse(nameOrIndex, out var index))
        {
            // Same convention as "workspace select --index": 1..n is 1-based, 0 is the first.
            if (index >= 1 && index <= list.Count) ws = list[index - 1];
            else if (index == 0 && list.Count > 0) ws = list[0];
        }
        ws ??= list.FirstOrDefault(w => string.Equals(w.Workspace.Id, nameOrIndex, StringComparison.Ordinal))
            ?? list.FirstOrDefault(w => string.Equals(w.Name, nameOrIndex, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(w => w.Name.Contains(nameOrIndex, StringComparison.OrdinalIgnoreCase));
        if (ws == null)
            return null;
        _viewModel.SelectedWorkspace = ws;
        return new AutomationFocusResult(ws.Workspace.Id, ws.Name, ws.SelectedSurface?.Surface.Id, ws.SelectedSurface?.FocusedPaneId);
    });

    public bool WriteToPane(string paneId, string text) => OnUi(() =>
    {
        foreach (var ws in _viewModel.Workspaces)
        {
            foreach (var surface in ws.Surfaces)
            {
                if (surface.GetSession(paneId) is { } session)
                {
                    session.Write(text);
                    return true;
                }
            }
        }
        return false;
    });

    public AutomationPaneText? ReadPane(string paneId)
    {
        var session = OnUi(() => _viewModel.Workspaces
            .SelectMany(ws => ws.Surfaces)
            .Select(s => s.GetSession(paneId))
            .FirstOrDefault(s => s != null));
        if (session == null)
            return null;

        // Copies taken under the buffer lock, off the UI thread; nothing else runs while it's held.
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

    private IReadOnlyList<PaletteItem> PaletteItems() => _viewModel.PaletteItemsProvider?.Invoke() ?? [];

    private static T? OnUi<T>(Func<T?> func)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
            return default;
        if (dispatcher.CheckAccess())
            return func();
        return dispatcher.Invoke(func, DispatcherPriority.Normal, CancellationToken.None, InvokeTimeout);
    }
}
