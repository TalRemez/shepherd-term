using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services.Resume;

namespace ShepherdTerm.Core.Services.Layouts;

/// <summary>Live state of a pane when its workspace is saved as a preset.</summary>
public sealed record PaneCaptureInfo(string? WorkingDirectory, string? Shell, string? DetectedAgent);

/// <summary>A startup command to type into a pane of a workspace created from a preset.</summary>
public sealed record PendingStartupCommand(string SurfaceId, string PaneId, string Command, bool RunOnOpen);

/// <summary>Converts between live workspaces and <see cref="LayoutPreset"/>s (pure; no UI, no I/O).</summary>
public static class LayoutPresetBuilder
{
    /// <summary>
    /// Builds a preset from a workspace: every surface's split tree (directions and ratios), pane
    /// names, and per pane the working directory, shell and a startup command defaulting to the
    /// agent detected in it (e.g. <c>claude</c>), not run on open.
    /// </summary>
    public static LayoutPreset Capture(Workspace workspace, string name, Func<Surface, string, PaneCaptureInfo?> paneInfo)
    {
        var preset = new LayoutPreset { Name = name.Trim() };
        foreach (var surface in workspace.Surfaces)
        {
            var leaves = surface.RootSplitNode.GetLeaves().Select(l => l.PaneId).ToList();
            preset.Surfaces.Add(new LayoutPresetSurface
            {
                Name = surface.Name,
                Root = CaptureNode(surface.RootSplitNode, surface, paneInfo),
                FocusedPaneIndex = Math.Max(0, leaves.IndexOf(surface.FocusedPaneId)),
            });
        }
        var selected = workspace.SelectedSurface != null ? workspace.Surfaces.IndexOf(workspace.SelectedSurface) : 0;
        preset.SelectedSurfaceIndex = Math.Max(0, selected);
        return preset;
    }

    private static LayoutPresetNode CaptureNode(SplitNode node, Surface surface, Func<Surface, string, PaneCaptureInfo?> paneInfo)
    {
        if (node.IsLeaf || node.First == null || node.Second == null)
        {
            var paneId = node.PaneId ?? "";
            var info = paneInfo(surface, paneId);
            surface.PaneCustomNames.TryGetValue(paneId, out var customName);
            return LayoutPresetNode.Leaf(new LayoutPresetPane
            {
                Name = string.IsNullOrWhiteSpace(customName) ? null : customName,
                WorkingDirectory = NullIfBlank(info?.WorkingDirectory),
                Shell = NullIfBlank(info?.Shell),
                StartupCommand = DefaultStartupCommand(info?.DetectedAgent),
                RunOnOpen = false,
            });
        }

        return LayoutPresetNode.Split(node.Direction, node.SplitRatio,
            CaptureNode(node.First, surface, paneInfo),
            CaptureNode(node.Second, surface, paneInfo));
    }

    /// <summary>The command that starts a detected agent ("claude", "codex"), or null.</summary>
    public static string? DefaultStartupCommand(string? agent)
    {
        var a = agent?.Trim().ToLowerInvariant();
        return a switch
        {
            AgentSessionInfo.Claude or "claudecode" or "claude code" => "claude",
            AgentSessionInfo.Codex => "codex",
            "aider" => "aider",
            _ => null,
        };
    }

    /// <summary>
    /// Creates the workspace model for a preset with fresh pane ids: split trees, ratios, pane
    /// names, and per-pane working directory and shell (as pane snapshots, which the surface uses
    /// to start each session). Returns the startup commands to type once the shells are up.
    /// </summary>
    public static Workspace Instantiate(LayoutPreset preset, string workspaceName, out List<PendingStartupCommand> startups)
    {
        startups = [];
        var workspace = new Workspace { Name = workspaceName };
        foreach (var surfacePreset in preset.Surfaces)
        {
            var surface = new Surface { Name = string.IsNullOrWhiteSpace(surfacePreset.Name) ? "Terminal" : surfacePreset.Name };
            var paneIds = new List<string>();
            surface.RootSplitNode = BuildNode(surfacePreset.Root ?? LayoutPresetNode.Leaf(new LayoutPresetPane()), surface, paneIds, startups);
            surface.FocusedPaneId = paneIds.Count == 0 ? null : paneIds[Math.Clamp(surfacePreset.FocusedPaneIndex, 0, paneIds.Count - 1)];
            workspace.Surfaces.Add(surface);
        }

        if (workspace.Surfaces.Count == 0)
            workspace.Surfaces.Add(new Surface { Name = "Terminal 1" });

        workspace.SelectedSurface = workspace.Surfaces[Math.Clamp(preset.SelectedSurfaceIndex, 0, workspace.Surfaces.Count - 1)];
        workspace.WorkingDirectory = preset.AllPanes.Select(p => p.WorkingDirectory).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        return workspace;
    }

    private static SplitNode BuildNode(LayoutPresetNode node, Surface surface, List<string> paneIds, List<PendingStartupCommand> startups)
    {
        if (node.IsLeaf || node.First == null || node.Second == null)
        {
            var pane = node.Pane ?? new LayoutPresetPane();
            var leaf = SplitNode.CreateLeaf();
            var paneId = leaf.PaneId!;
            paneIds.Add(paneId);

            if (!string.IsNullOrWhiteSpace(pane.Name))
                surface.PaneCustomNames[paneId] = pane.Name.Trim();

            if (!string.IsNullOrWhiteSpace(pane.WorkingDirectory) || !string.IsNullOrWhiteSpace(pane.Shell))
            {
                surface.PaneSnapshots[paneId] = new PaneStateSnapshot
                {
                    WorkingDirectory = NullIfBlank(pane.WorkingDirectory),
                    Shell = NullIfBlank(pane.Shell),
                };
            }

            var command = TeamsAnswerKeys.SanitizeTypedText(pane.StartupCommand);
            if (command.Length > 0)
                startups.Add(new PendingStartupCommand(surface.Id, paneId, command, pane.RunOnOpen));
            return leaf;
        }

        var direction = Enum.TryParse<SplitDirection>(node.Direction, ignoreCase: true, out var d) ? d : SplitDirection.Vertical;
        return new SplitNode
        {
            IsLeaf = false,
            Direction = direction,
            SplitRatio = double.IsFinite(node.Ratio) ? Math.Clamp(node.Ratio, SplitNode.MinSplitRatio, SplitNode.MaxSplitRatio) : 0.5,
            First = BuildNode(node.First, surface, paneIds, startups),
            Second = BuildNode(node.Second, surface, paneIds, startups),
        };
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>A pane that a layout startup command is typed into (a session in the app; fakes in tests).</summary>
public interface IStartupPane : IResumePane
{
    /// <summary>The shell has drawn something already (output may have arrived before we subscribed).</summary>
    bool HasOutput { get; }

    /// <summary>Sends Enter (a separate write, after the text).</summary>
    void PressEnter();
}

public enum StartupTypeOutcome { PreTyped, Ran, NothingToType, ShellNotReady, Cancelled }

/// <summary>
/// Types a preset's startup command once the new shell is at its prompt (same readiness rule and
/// sanitization as resume pre-typing, <see cref="ResumeTyper"/>). Enter is pressed only when the
/// preset says "run on open", as a separate write after <paramref name="enterDelay"/> (agents treat
/// text+CR in one chunk as a paste).
/// </summary>
public static class LayoutStartupTyper
{
    public static async Task<StartupTypeOutcome> RunAsync(
        IStartupPane pane, string? command, bool runOnOpen, ResumeTimings timings, TimeSpan enterDelay, CancellationToken ct = default)
    {
        var text = TeamsAnswerKeys.SanitizeTypedText(command);
        if (text.Length == 0)
            return StartupTypeOutcome.NothingToType;

        // A daemon session may still be starting: don't count silence before the shell said anything.
        if (!await WaitForFirstOutputAsync(pane, timings, ct).ConfigureAwait(false))
            return ct.IsCancellationRequested ? StartupTypeOutcome.Cancelled : StartupTypeOutcome.ShellNotReady;

        var reason = await ResumeTyper.WaitForPromptAsync(pane, timings, ct, promptBaseline: 0).ConfigureAwait(false);
        if (reason == PromptReadyReason.Cancelled)
            return StartupTypeOutcome.Cancelled;
        if (reason == PromptReadyReason.TimedOut)
            return StartupTypeOutcome.ShellNotReady;

        pane.Type(text);
        if (!runOnOpen)
            return StartupTypeOutcome.PreTyped;

        try { await Task.Delay(enterDelay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return StartupTypeOutcome.PreTyped; }
        pane.PressEnter();
        return StartupTypeOutcome.Ran;
    }

    private static async Task<bool> WaitForFirstOutputAsync(IStartupPane pane, ResumeTimings timings, CancellationToken ct)
    {
        int seen = 0;
        void OnOutput() => Interlocked.Exchange(ref seen, 1);
        pane.OutputReceived += OnOutput;
        try
        {
            long start = timings.NowMs();
            while (!pane.HasOutput && Volatile.Read(ref seen) == 0 && pane.PromptCount == 0)
            {
                if (ct.IsCancellationRequested || timings.NowMs() - start >= timings.MaxWait.TotalMilliseconds)
                    return false;
                try { await Task.Delay(timings.Poll, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            return true;
        }
        finally
        {
            pane.OutputReceived -= OnOutput;
        }
    }
}
