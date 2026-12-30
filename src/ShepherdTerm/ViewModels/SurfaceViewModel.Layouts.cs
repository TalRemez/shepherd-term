namespace ShepherdTerm.ViewModels;

// Layout presets: what a pane was started with.
public partial class SurfaceViewModel
{
    /// <summary>The shell this pane was explicitly started with (null = default shell from settings).</summary>
    public string? GetPaneShell(string paneId) => _paneShells.GetValueOrDefault(paneId);
}
