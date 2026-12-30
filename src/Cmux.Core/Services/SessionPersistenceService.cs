using System.Text.Json;
using Cmux.Core.Models;

namespace Cmux.Core.Services;

/// <summary>
/// Saves and restores the application session state (window layout, workspaces,
/// surfaces, split pane layout, working directories) to/from a JSON file.
/// </summary>
public class SessionPersistenceService
{
    private static readonly string StateDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux");

    private static readonly string StatePath = Path.Combine(StateDir, "session.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // Serializes concurrent Save/Load calls so two writers never share the same temp file.
    private static readonly object FileLock = new();

    /// <summary>Default location of the session file (%LOCALAPPDATA%\cmux\session.json).</summary>
    public static string DefaultStatePath => StatePath;

    public static SessionState? Load() => Load(StatePath);

    /// <summary>
    /// Loads session state from <paramref name="statePath"/>. Returns null when the file does not
    /// exist or cannot be parsed. A corrupt file is preserved as <c>*.corrupt-*</c> so the next
    /// <see cref="Save(SessionState, string)"/> does not silently destroy it.
    /// </summary>
    public static SessionState? Load(string statePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statePath);

        lock (FileLock)
        {
            string json;
            try
            {
                if (!File.Exists(statePath)) return null;
                json = File.ReadAllText(statePath);
            }
            catch
            {
                return null;
            }

            try
            {
                var state = JsonSerializer.Deserialize<SessionState>(json, JsonOptions);
                if (state == null)
                {
                    BackupCorruptFile(statePath);
                    return null;
                }

                Normalize(state);
                return state;
            }
            catch
            {
                BackupCorruptFile(statePath);
                return null;
            }
        }
    }

    public static void Save(SessionState state) => Save(state, StatePath);

    /// <summary>
    /// Atomically writes <paramref name="state"/> to <paramref name="statePath"/>
    /// (unique temp file in the same directory, then replace). Failures are swallowed.
    /// </summary>
    public static void Save(SessionState state, string statePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statePath);

        lock (FileLock)
        {
            string? tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(statePath));
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(state, JsonOptions);
                // Write to temp file then rename for atomicity
                tempPath = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, statePath, overwrite: true);
                tempPath = null;
            }
            catch
            {
                // Best effort — don't crash on save failure
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    private static void BackupCorruptFile(string statePath)
    {
        try
        {
            var backup = $"{statePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
            File.Copy(statePath, backup, overwrite: true);
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>Replaces nulls coming from hand-edited / partial JSON with empty collections.</summary>
    private static void Normalize(SessionState state)
    {
        state.Workspaces ??= [];
        state.Workspaces.RemoveAll(w => w == null);
        foreach (var ws in state.Workspaces)
        {
            ws.Id ??= "";
            ws.Name ??= "";
            ws.Surfaces ??= [];
            ws.Surfaces.RemoveAll(s => s == null);
            foreach (var surface in ws.Surfaces)
            {
                surface.Id ??= "";
                surface.Name ??= "";
                surface.PaneCustomNames ??= [];
                surface.PaneSnapshots ??= [];
            }
        }
    }


    public static SessionState BuildState(
        IReadOnlyList<Workspace> workspaces,
        int? selectedWorkspaceIndex,
        double windowX, double windowY, double windowWidth, double windowHeight,
        bool isMaximized, double sidebarWidth, bool sidebarVisible, bool compactSidebar)
    {
        var state = new SessionState
        {
            Version = 1,
            SelectedWorkspaceIndex = selectedWorkspaceIndex,
            Window = new WindowState
            {
                X = windowX,
                Y = windowY,
                Width = windowWidth,
                Height = windowHeight,
                IsMaximized = isMaximized,
                SidebarWidth = sidebarWidth,
                SidebarVisible = sidebarVisible,
                CompactSidebar = compactSidebar,
            },
        };

        foreach (var ws in workspaces)
        {
            var wsState = new WorkspaceState
            {
                Id = ws.Id,
                Name = ws.Name,
                IconGlyph = ws.IconGlyph,
                AccentColor = ws.AccentColor,
                WorkingDirectory = ws.WorkingDirectory,
                SelectedSurfaceIndex = ws.Surfaces.IndexOf(ws.SelectedSurface!),
            };

            foreach (var surface in ws.Surfaces)
            {
                var surfState = new SurfaceState
                {
                    Id = surface.Id,
                    Name = surface.Name,
                    FocusedPaneId = surface.FocusedPaneId,
                    PaneCustomNames = new Dictionary<string, string>(surface.PaneCustomNames),
                    PaneSnapshots = surface.PaneSnapshots.ToDictionary(
                        kvp => kvp.Key,
                        kvp => ClonePaneSnapshot(kvp.Value)),
                    RootNode = SerializeSplitNode(surface.RootSplitNode),
                };
                wsState.Surfaces.Add(surfState);
            }

            state.Workspaces.Add(wsState);
        }

        return state;
    }

    private static PaneStateSnapshot ClonePaneSnapshot(PaneStateSnapshot source)
    {
        return new PaneStateSnapshot
        {
            CapturedAt = source.CapturedAt,
            WorkingDirectory = source.WorkingDirectory,
            Shell = source.Shell,
            AgentSession = source.AgentSession,
            CommandHistory = source.CommandHistory.ToList(),
            BufferSnapshot = source.BufferSnapshot == null
                ? null
                : new Cmux.Core.Terminal.TerminalBufferSnapshot
                {
                    Cols = source.BufferSnapshot.Cols,
                    Rows = source.BufferSnapshot.Rows,
                    CursorRow = source.BufferSnapshot.CursorRow,
                    CursorCol = source.BufferSnapshot.CursorCol,
                    ScrollbackLines = source.BufferSnapshot.ScrollbackLines.ToList(),
                    ScreenLines = source.BufferSnapshot.ScreenLines.ToList(),
                },
            AgentSession = source.AgentSession?.Clone(),
        };
    }

    private static SplitNodeState SerializeSplitNode(SplitNode node)
    {
        return new SplitNodeState
        {
            IsLeaf = node.IsLeaf,
            Direction = node.Direction.ToString(),
            SplitRatio = node.SplitRatio,
            PaneId = node.PaneId,
            First = node.First != null ? SerializeSplitNode(node.First) : null,
            Second = node.Second != null ? SerializeSplitNode(node.Second) : null,
        };
    }


    /// <summary>
    /// Rebuilds a <see cref="SplitNode"/> tree from persisted state, repairing anything a
    /// corrupt or hand-edited file could contain: a container missing a child collapses to the
    /// surviving child, a leaf without a pane id gets a fresh id, ratios are clamped to
    /// [<see cref="SplitNode.MinSplitRatio"/>, <see cref="SplitNode.MaxSplitRatio"/>] and the
    /// direction is parsed case-insensitively (undefined values fall back to Vertical).
    /// </summary>
    public static SplitNode DeserializeSplitNode(SplitNodeState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var first = state.First != null ? DeserializeSplitNode(state.First) : null;
        var second = state.Second != null ? DeserializeSplitNode(state.Second) : null;

        // Containers need both children; a container with one child is replaced by that child,
        // and one with none becomes a fresh leaf (keeping any pane id it carried).
        bool isLeaf = state.IsLeaf || first == null || second == null;
        if (!state.IsLeaf && (first == null) != (second == null))
            return first ?? second!;

        if (isLeaf)
        {
            return new SplitNode
            {
                IsLeaf = true,
                Direction = ParseDirection(state.Direction),
                SplitRatio = 0.5,
                PaneId = string.IsNullOrWhiteSpace(state.PaneId) ? Guid.NewGuid().ToString() : state.PaneId,
            };
        }

        return new SplitNode
        {
            IsLeaf = false,
            Direction = ParseDirection(state.Direction),
            SplitRatio = ClampRatio(state.SplitRatio),
            PaneId = null,
            First = first,
            Second = second,
        };
    }

    private static SplitDirection ParseDirection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return SplitDirection.Vertical;

        var trimmed = value.Trim();
        // Reject numeric strings: Enum.TryParse would accept "7" and yield an undefined value.
        if (trimmed.Length > 0 && (char.IsDigit(trimmed[0]) || trimmed[0] is '-' or '+'))
            return SplitDirection.Vertical;

        return Enum.TryParse<SplitDirection>(trimmed, ignoreCase: true, out var dir) && Enum.IsDefined(dir)
            ? dir
            : SplitDirection.Vertical;
    }

    private static double ClampRatio(double ratio)
    {
        if (double.IsNaN(ratio) || double.IsInfinity(ratio))
            return 0.5;
        return Math.Clamp(ratio, SplitNode.MinSplitRatio, SplitNode.MaxSplitRatio);
    }
}
