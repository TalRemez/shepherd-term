using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services.Layouts;
using ShepherdTerm.Core.Services.Resume;

namespace ShepherdTerm.ViewModels;

// Layout presets: save a workspace's layout, create workspaces from presets.
public partial class MainViewModel
{
    /// <summary>Presets in %LOCALAPPDATA%\ShepherdTerm\layouts plus the built-ins.</summary>
    public static LayoutPresetStore LayoutPresets { get; } = new();

    /// <summary>Wait for the prompt like resume pre-typing does; Enter as a separate write.</summary>
    private static readonly TimeSpan StartupEnterDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// The workspace as a preset: surfaces, split trees and ratios, pane names, and per pane the
    /// working directory, shell and the agent detected there as the default startup command.
    /// </summary>
    public static LayoutPreset CapturePreset(WorkspaceViewModel workspace, string name)
    {
        return LayoutPresetBuilder.Capture(workspace.Workspace, name, (surface, paneId) =>
        {
            var surfaceVm = workspace.Surfaces.FirstOrDefault(s => ReferenceEquals(s.Surface, surface));
            var session = surfaceVm?.GetSession(paneId);
            surface.PaneSnapshots.TryGetValue(paneId, out var snapshot);
            return new PaneCaptureInfo(
                session?.WorkingDirectory ?? snapshot?.WorkingDirectory,
                surfaceVm?.GetPaneShell(paneId) ?? snapshot?.Shell,
                ShepherdTerm.Services.PaneResume.AgentSessionFor(paneId)?.Agent ?? surfaceVm?.GetAgentSession(paneId)?.Agent);
        });
    }

    /// <summary>
    /// Creates and selects a workspace laid out like <paramref name="preset"/>, then types each
    /// pane's startup command once its shell is at the prompt (Enter only for "run on open").
    /// </summary>
    public WorkspaceViewModel CreateWorkspaceFromPreset(LayoutPreset preset)
    {
        var workspace = LayoutPresetBuilder.Instantiate(preset, $"{preset.Name} {Workspaces.Count + 1}", out var startups);
        var vm = new WorkspaceViewModel(workspace, _notificationService);
        Workspaces.Add(vm);
        SelectedWorkspace = vm;

        foreach (var startup in startups)
        {
            var session = vm.Surfaces.FirstOrDefault(s => s.Surface.Id == startup.SurfaceId)?.GetSession(startup.PaneId);
            if (session == null)
                continue;
            var pane = new ShepherdTerm.Services.LayoutStartupPane(session);
            _ = Task.Run(() => LayoutStartupTyper.RunAsync(pane, startup.Command, startup.RunOnOpen, new ResumeTimings(), StartupEnterDelay));
        }
        return vm;
    }

    /// <summary>New workspaces start from the default preset when one is set and still exists.</summary>
    private bool TryCreateWorkspaceFromDefaultPreset()
    {
        var name = SettingsService.Current.DefaultLayoutPreset;
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var preset = LayoutPresets.Find(name);
        if (preset == null)
            return false;
        CreateWorkspaceFromPreset(preset);
        return true;
    }
}
