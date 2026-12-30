using System.Text.Json.Serialization;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services.Layouts;

/// <summary>
/// A saved workspace layout: surfaces, their split trees (with ratios) and per-pane working
/// directory, shell, name and optional startup command. Stored as
/// <c>%LOCALAPPDATA%\ShepherdTerm\layouts\&lt;name&gt;.json</c> (<see cref="LayoutPresetStore"/>).
/// </summary>
public sealed class LayoutPreset
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<LayoutPresetSurface> Surfaces { get; set; } = [];
    public int SelectedSurfaceIndex { get; set; }

    /// <summary>Shipped with Shepherd Term (not a file; can't be renamed or deleted).</summary>
    [JsonIgnore]
    public bool IsBuiltIn { get; set; }

    /// <summary>All panes in layout order (surface by surface, leaves left to right / top to bottom).</summary>
    [JsonIgnore]
    public IEnumerable<LayoutPresetPane> AllPanes =>
        Surfaces.SelectMany(s => s.Root?.Leaves() ?? []).Select(n => n.Pane!).Where(p => p != null);

    [JsonIgnore]
    public int PaneCount => AllPanes.Count();
}

public sealed class LayoutPresetSurface
{
    public string Name { get; set; } = "Terminal 1";
    public LayoutPresetNode? Root { get; set; }
    /// <summary>Index of the focused pane among the surface's leaves.</summary>
    public int FocusedPaneIndex { get; set; }
}

/// <summary>A split-tree node: a leaf has <see cref="Pane"/>, a container has both children.</summary>
public sealed class LayoutPresetNode
{
    /// <summary>"Vertical" (side by side) or "Horizontal" (stacked), as <see cref="SplitDirection"/>.</summary>
    public string? Direction { get; set; }
    public double Ratio { get; set; } = 0.5;
    public LayoutPresetNode? First { get; set; }
    public LayoutPresetNode? Second { get; set; }
    public LayoutPresetPane? Pane { get; set; }

    [JsonIgnore]
    public bool IsLeaf => Pane != null;

    public IEnumerable<LayoutPresetNode> Leaves()
    {
        if (IsLeaf)
        {
            yield return this;
            yield break;
        }
        if (First != null)
            foreach (var l in First.Leaves()) yield return l;
        if (Second != null)
            foreach (var l in Second.Leaves()) yield return l;
    }

    public static LayoutPresetNode Leaf(LayoutPresetPane pane) => new() { Pane = pane };

    public static LayoutPresetNode Split(SplitDirection direction, double ratio, LayoutPresetNode first, LayoutPresetNode second) => new()
    {
        Direction = direction.ToString(),
        Ratio = ratio,
        First = first,
        Second = second,
    };
}

public sealed class LayoutPresetPane
{
    public string? Name { get; set; }
    public string? WorkingDirectory { get; set; }
    /// <summary>Shell path/command; null = the default shell from settings.</summary>
    public string? Shell { get; set; }
    /// <summary>Typed into the new shell once it is at its prompt (sanitized; no control characters).</summary>
    public string? StartupCommand { get; set; }
    /// <summary>Press Enter after typing <see cref="StartupCommand"/>. False = pre-typed only, the user presses Enter.</summary>
    public bool RunOnOpen { get; set; }
}
