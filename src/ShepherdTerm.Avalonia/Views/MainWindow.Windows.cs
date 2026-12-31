using Avalonia.Controls;
using Avalonia.Input;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

// History, logs, session vault, snippets, about and the shortcuts list.
public partial class MainWindow
{
    /// <summary>Snippets in &lt;home&gt;/snippets (shared by every window of this instance).</summary>
    internal static SnippetService Snippets => _snippets ??= new SnippetService();
    private static SnippetService? _snippets;

    private SnippetPicker? _snippetPicker;

    /// <summary>Wire-up (coordinator: call from InitializeFeatures).</summary>
    private void InitWindows()
    {
        var snippets = new Button { Classes = { "icon" }, Content = "✎", Name = "SnippetsButton" };
        ToolTip.SetTip(snippets, "Snippets");
        global::Avalonia.Automation.AutomationProperties.SetName(snippets, "Snippets");
        snippets.Click += (_, _) => ToggleSnippetPicker();
        Toolbar.Children.Add(snippets);
    }

    /// <summary>History, logs and vault shortcuts (coordinator: call from FeatureShortcut).</summary>
    private bool WindowsShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (!primary)
            return key == Key.Escape && _snippetPicker is { IsOpen: true } && CloseSnippetPicker();
        switch (key)
        {
            case Key.H when alt && !shift: OpenCommandHistoryPicker(); return true;
            case Key.H when shift && !alt: InsertLastCommandFromHistory(); return true;
            case Key.L when shift && !alt: OpenLogsWindow(); return true;
            case Key.V when shift && !alt: OpenSessionVault(); return true;
            default: return false;
        }
    }

    private bool CloseSnippetPicker()
    {
        _snippetPicker?.Close();
        return true;
    }

    // ── Typing into the focused pane ─────────────────────────────

    /// <summary>
    /// Types <paramref name="command"/> into the focused pane: control characters stripped (no
    /// smuggled escape sequences), newlines become spaces. Enter only when <paramref name="run"/>,
    /// as its own write. Returns an error text, or null.
    /// </summary>
    internal string? SendToFocusedPane(string command, bool run)
    {
        var surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        if (surface?.FocusedPaneId is not { } paneId || surface.GetSession(paneId) is not { } session)
            return "No focused pane.";
        var text = TeamsAnswerKeys.SanitizeTypedText(command);
        if (text.Length == 0)
            return "Nothing to type.";
        session.Write(text);
        if (run)
        {
            surface.RegisterCommandSubmission(paneId, text);
            session.Write("\r");
        }
        FocusCurrentTerminal();
        return null;
    }

    // ── History ──────────────────────────────────────────────────

    internal void OpenCommandHistoryPicker() => _ = OpenCommandHistoryPickerAsync();

    private async Task OpenCommandHistoryPickerAsync()
    {
        var surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        if (surface?.FocusedPaneId is not { } paneId)
            return;
        var history = surface.GetCommandHistory(paneId);
        if (history.Count == 0)
        {
            await SettingsKit.ShowMessageAsync(this, "History", "No command history found yet for this pane.");
            return;
        }
        var label = paneId.Length <= 8 ? paneId : paneId[..8];
        var window = new HistoryWindow(history,
            insertAction: command => SendToFocusedPane(command, run: false),
            runAction: command => SendToFocusedPane(command, run: true),
            title: $"Command History · Pane {label}");
        await window.ShowDialog(this);
        FocusCurrentTerminal();
    }

    /// <summary>Types the pane's last command (never presses Enter).</summary>
    internal void InsertLastCommandFromHistory()
    {
        var surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        if (surface?.FocusedPaneId is not { } paneId)
            return;
        var history = surface.GetCommandHistory(paneId);
        if (history.Count == 0)
        {
            _ = SettingsKit.ShowMessageAsync(this, "History", "No command history found yet for this pane.");
            return;
        }
        SendToFocusedPane(history[^1], run: false);
    }

    // ── Logs, vault, about, shortcuts ────────────────────────────

    internal void OpenLogsWindow() =>
        _ = ShowAndRefocusAsync(new LogsWindow(AppServices.CommandLog, ViewModel, SendToFocusedPane, OpenSessionVault));

    internal void OpenSessionVault() => _ = ShowAndRefocusAsync(new SessionVaultWindow(AppServices.CommandLog, ViewModel));

    internal void OpenAboutWindow() => _ = ShowAndRefocusAsync(new AboutWindow());

    internal void OpenShortcutsWindow() => _ = ShowAndRefocusAsync(new ShortcutsWindow());

    private async Task ShowAndRefocusAsync(Window window)
    {
        // Owned by the topmost open dialog (the vault can open from the logs window).
        var owner = OwnedWindows.LastOrDefault(w => w.IsVisible) ?? (Window)this;
        await window.ShowDialog(owner);
        if (owner == this)
            FocusCurrentTerminal();
    }

    // ── Snippets ─────────────────────────────────────────────────

    internal SnippetPicker SnippetPickerControl => _snippetPicker ??= CreateSnippetPicker();

    private SnippetPicker CreateSnippetPicker()
    {
        var picker = new SnippetPicker(Snippets)
        {
            ConfirmDelete = snippet => SettingsKit.ConfirmAsync(this, "Delete Snippet", $"Delete snippet '{snippet.Name}'?"),
        };
        picker.SnippetSelected += OnSnippetSelected;
        picker.Closed += FocusCurrentTerminal;
        OverlayHost.Children.Add(picker);
        return picker;
    }

    internal void ToggleSnippetPicker()
    {
        if (SnippetPickerControl.IsOpen)
            SnippetPickerControl.Close();
        else
            SnippetPickerControl.Show();
    }

    /// <summary>Types the snippet into the focused pane as written (like the WPF app; a multi-line snippet runs its lines).</summary>
    private void OnSnippetSelected(Snippet snippet)
    {
        var surface = ViewModel.SelectedWorkspace?.SelectedSurface;
        if (surface?.FocusedPaneId is { } paneId && surface.GetSession(paneId) is { } session)
        {
            session.Write(snippet.Resolve());
            Snippets.IncrementUseCount(snippet.Id);
        }
        SnippetPickerControl.Close();
    }
}
