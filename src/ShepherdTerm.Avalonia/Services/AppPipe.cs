using System.Text.Json;
using Avalonia.Threading;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Services.Automation;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Updates;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>What the app pipe needs from the window (the pane model lives there).</summary>
public interface IPaneDirectory
{
    /// <summary>Panes in layout order: id, display name, focused.</summary>
    IReadOnlyList<(string Id, string Name, bool Focused)> Panes();
    TerminalSession? Session(string paneId);
    bool Focus(string paneId);
    /// <summary>Keyboard-equivalent write (already sanitized).</summary>
    bool Write(string paneId, string text);
}

/// <summary>
/// The app's CLI pipe (<c>sterm …</c>, automation, perf scripts): the instance's pipe name from
/// <see cref="Core.Config.ShepherdInstance"/>, the automation commands through Core's
/// <see cref="AutomationCommandHandler"/> (routed before any UI hop, as in the WPF app), the rest
/// marshalled onto the UI thread.
/// </summary>
public sealed class AppPipe : IDisposable
{
    private readonly NamedPipeServer _server;
    private readonly AutomationCommandHandler _automation;
    private readonly IPaneDirectory _panes;

    public AppPipe(Core.Config.ShepherdInstance instance, IPaneDirectory panes)
    {
        _panes = panes;
        _automation = new AutomationCommandHandler(new Host(panes), new LayoutPresetStore());
        _server = new NamedPipeServer(instance.Name) { OnCommand = HandleAsync };
        _server.Start();
    }

    private async Task<string> HandleAsync(string command, Dictionary<string, string> args)
    {
        if (AutomationCommandHandler.Handles(command))
            return await _automation.HandleAsync(command, args);
        return await Dispatcher.UIThread.InvokeAsync(() => command switch
        {
            "STATUS" => JsonSerializer.Serialize(new
            {
                version = SemVersion.CurrentText,
                instance = App.Instance.Name,
                pid = Environment.ProcessId,
                frontend = "avalonia",
            }),
            "PANE.LIST" => JsonSerializer.Serialize(new
            {
                panes = _panes.Panes().Select((p, i) => new { index = i + 1, id = p.Id, name = p.Name, focused = p.Focused }).ToList(),
            }),
            _ => JsonSerializer.Serialize(new { error = $"Unknown command: {command}" }),
        });
    }

    public void Dispose() => _server.Dispose();

    private sealed class Host(IPaneDirectory panes) : IAutomationHost
    {
        public IReadOnlyList<AutomationPaletteEntry> PaletteEntries() => [];
        public bool RunPaletteEntry(string title) => false;
        public AutomationWorkspace CreateWorkspace(string? name, LayoutPreset? preset) =>
            throw new NotSupportedException("Workspaces are not available in this preview yet.");
        public bool OpenSearchAll(string query) => false;
        public AutomationFocusResult? FocusPane(string paneId) =>
            OnUi(() => panes.Focus(paneId)) ? new AutomationFocusResult("", "", null, paneId) : null;
        public AutomationFocusResult? FocusWorkspace(string nameOrIndex) => null;
        public bool WriteToPane(string paneId, string text) => OnUi(() => panes.Write(paneId, text));

        public AutomationPaneText? ReadPane(string paneId)
        {
            var session = OnUi(() => panes.Session(paneId));
            if (session == null)
                return null;
            // Copies under the buffer lock, off the UI thread (AGENTS.md: no per-line work under the lock).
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

        private static T OnUi<T>(Func<T> f) =>
            Dispatcher.UIThread.CheckAccess() ? f() : Dispatcher.UIThread.Invoke(f, DispatcherPriority.Normal);
    }
}
