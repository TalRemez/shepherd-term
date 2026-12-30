using System.Linq;
using System.Windows;
using ShepherdTerm.Controls;

namespace ShepherdTerm.Views;

// Command-palette actions for command blocks (see TerminalControl.Blocks.cs).
public partial class MainWindow
{
    /// <summary>Copies the output of the focused pane's most recent finished command.</summary>
    private void CopyLastCommandOutput()
    {
        if (GetCurrentPaneContext() is not { } context)
            return;
        var session = context.Surface.GetSession(context.PaneId);
        if (session == null)
            return;

        var terminal = FindVisualChildren<TerminalControl>(ContentArea).FirstOrDefault(t => t.Session == session);
        var text = session.Blocks.GetLastOutputText();
        if (string.IsNullOrEmpty(text))
        {
            terminal?.ShowToast("No command output recorded yet (needs shell integration: OSC 133)");
            return;
        }

        try
        {
            Clipboard.SetText(text);
            terminal?.ShowToast("Copied last command output");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            terminal?.ShowToast("Clipboard is busy, try again");
        }
    }
}
