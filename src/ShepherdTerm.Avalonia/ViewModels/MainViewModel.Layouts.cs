using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Resume;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.ViewModels;

// Layout presets: save a workspace's layout, create workspaces from presets (port of the WPF partial).
public partial class MainViewModel
{
    /// <summary>Presets in &lt;home&gt;/layouts plus the built-ins.</summary>
    public static LayoutPresetStore LayoutPresets { get; } = new();

    /// <summary>Wait for the prompt like resume pre-typing does; Enter as a separate write.</summary>
    private static readonly TimeSpan StartupEnterDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>The workspace as a preset: surfaces, split trees and ratios, pane names, cwd, shell and detected agent.</summary>
    public static LayoutPreset CapturePreset(WorkspaceViewModel workspace, string name) =>
        LayoutPresetBuilder.Capture(workspace.Workspace, name, (surface, paneId) =>
        {
            var surfaceVm = workspace.Surfaces.FirstOrDefault(s => ReferenceEquals(s.Surface, surface));
            var session = surfaceVm?.GetSession(paneId);
            surface.PaneSnapshots.TryGetValue(paneId, out var snapshot);
            return new PaneCaptureInfo(
                session?.WorkingDirectory ?? snapshot?.WorkingDirectory,
                surfaceVm?.GetPaneShell(paneId) ?? snapshot?.Shell,
                PaneResume.AgentSessionFor(paneId)?.Agent ?? surfaceVm?.GetAgentSession(paneId)?.Agent);
        });

    /// <summary>
    /// Creates and selects a workspace laid out like <paramref name="preset"/>, then types each
    /// pane's startup command once its shell is at the prompt (Enter only for "run on open").
    /// Preset panes are fresh panes: never registered for resume.
    /// </summary>
    public WorkspaceViewModel CreateWorkspaceFromPreset(LayoutPreset preset)
    {
        var workspace = LayoutPresetBuilder.Instantiate(preset, $"{preset.Name} {Workspaces.Count + 1}", out var startups);
        var vm = new WorkspaceViewModel(workspace, Notifications);
        Workspaces.Add(vm);
        SelectedWorkspace = vm;
        foreach (var startup in startups)
        {
            var session = vm.Surfaces.FirstOrDefault(s => s.Surface.Id == startup.SurfaceId)?.GetSession(startup.PaneId);
            if (session == null)
                continue;
            var pane = new LayoutStartupPane(session);
            _ = Task.Run(() => LayoutStartupTyper.RunAsync(pane, startup.Command, startup.RunOnOpen, new ResumeTimings(), StartupEnterDelay));
        }
        return vm;
    }

    /// <summary>New workspaces start from the default preset when one is set and still exists.</summary>
    private bool TryCreateWorkspaceFromDefaultPreset()
    {
        var name = SettingsService.Current.DefaultLayoutPreset;
        if (string.IsNullOrWhiteSpace(name) || LayoutPresets.Find(name) is not { } preset)
            return false;
        CreateWorkspaceFromPreset(preset);
        return true;
    }
}

/// <summary><see cref="IStartupPane"/> over a real session (layout preset startup commands).</summary>
public sealed class LayoutStartupPane : IStartupPane
{
    private readonly TerminalSession _session;

    public LayoutStartupPane(TerminalSession session)
    {
        _session = session;
        _session.RawOutputReceived += _ => OutputReceived?.Invoke();
    }

    public string PaneId => _session.PaneId;
    public long PromptCount => _session.PromptCount;
    public event Action? OutputReceived;

    /// <summary>A shell that drew its prompt moved the cursor (or scrolled).</summary>
    public bool HasOutput
    {
        get
        {
            using (_session.LockForRead())
                return _session.Buffer.CursorRow > 0 || _session.Buffer.CursorCol > 0 || _session.Buffer.ScrollbackCount > 0;
        }
    }

    public void Type(string text) => _session.Write(text);
    public void PressEnter() => _session.Write("\r");
    public bool ShowNotice(string text) => _session.WriteLocalNotice(text);
}
