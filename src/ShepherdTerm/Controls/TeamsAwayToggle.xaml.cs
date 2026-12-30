using System.Windows.Controls;

namespace ShepherdTerm.Controls;

/// <summary>The "Away from Shepherd Term" pill. DataContext: <see cref="ViewModels.TeamsAwayState"/>.</summary>
public partial class TeamsAwayToggle : UserControl
{
    public TeamsAwayToggle()
    {
        InitializeComponent();
    }

    /// <summary>The toggle button (UI tests click it).</summary>
    public Button Button => AwayButton;
}
