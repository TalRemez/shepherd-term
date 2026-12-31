using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using ShepherdTerm.Avalonia.Platform;
using ShepherdTerm.Avalonia.Terminal;

namespace ShepherdTerm.Avalonia.Views;

// The macOS menu bar (Platform/MacMenu.cs): the main window's menus and what each command does.
// Commands go to the window's existing actions; Edit commands go to the focused control (a text
// box in an overlay, else the focused pane), like AppKit's first responder.
public partial class MainWindow
{
    private readonly MenuShortcutGate _menuGate = new();

    /// <summary>Shared by the application menu (App.cs) and the window menus.</summary>
    internal MenuShortcutGate MenuGate => _menuGate;

    private void InitMacMenu()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        NativeMenu.SetMenu(this, MacMenuModel.ToNativeMenu(MacMenuModel.WindowMenus, RunMenuCommand, _menuGate));
        // Remember every Cmd chord the window or a pane handled, so a menu key equivalent for the
        // same key press doesn't run it a second time.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Handled && e.KeyModifiers.HasFlag(KeyModifiers.Meta))
                _menuGate.KeyboardHandled(e.Key, e.KeyModifiers);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>The window's key handling skips a Cmd chord the menu has just run.</summary>
    private bool MenuJustRan(KeyEventArgs e) =>
        OperatingSystem.IsMacOS() && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && _menuGate.KeyboardShouldSkip(e.Key, e.KeyModifiers);

    /// <summary>The focused control of the active window (main window or a tool window).</summary>
    private static IInputElement? FocusedElement()
    {
        var lifetime = global::Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var active = lifetime?.Windows.FirstOrDefault(w => w.IsActive);
        return active?.FocusManager?.GetFocusedElement();
    }

    internal void RunMenuCommand(MacMenuCommand command)
    {
        var ws = ViewModel.SelectedWorkspace;
        var surface = CurrentSurface;
        switch (command)
        {
            case MacMenuCommand.About: OpenAboutWindow(); break;
            case MacMenuCommand.Settings: _ = OpenSettingsAsync(); break;
            case MacMenuCommand.HideApp: PlatformIntegration.HideApp(); break;
            case MacMenuCommand.HideOthers: PlatformIntegration.HideOtherApps(); break;
            case MacMenuCommand.ShowAll: PlatformIntegration.ShowAllApps(); break;
            // Same path as closing the window: Closing saves the session, then the app exits.
            case MacMenuCommand.Quit:
                if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.TryShutdown();
                else
                    Close();
                break;
            case MacMenuCommand.NewWorkspace: ViewModel.CreateNewWorkspace(); break;
            case MacMenuCommand.NewTab: ws?.CreateNewSurface(); break;
            case MacMenuCommand.SplitRight: surface?.SplitRight(); break;
            case MacMenuCommand.SplitDown: surface?.SplitDown(); break;
            case MacMenuCommand.RenameWorkspace: _ = RenameWorkspaceAsync(); break;
            case MacMenuCommand.ClosePane: surface?.ClosePane(); break;
            case MacMenuCommand.CloseWorkspace: ViewModel.CloseWorkspace(ws); break;
            case MacMenuCommand.Copy: EditCommand(t => t.Copy(), t => t.CopyFromMenu()); break;
            case MacMenuCommand.Paste: EditCommand(t => t.Paste(), t => t.PasteFromMenu()); break;
            case MacMenuCommand.SelectAll: EditCommand(t => t.SelectAll(), t => t.SelectAllFromMenu()); break;
            case MacMenuCommand.ClearTerminal: FocusedTerminal()?.ClearFromMenu(); break;
            case MacMenuCommand.Find: OpenSearch(); break;
            case MacMenuCommand.FindAllPanes: ToggleSearchAll(); break;
            case MacMenuCommand.CommandPalette: TogglePalette(); break;
            case MacMenuCommand.ToggleSidebar: ViewModel.ToggleSidebar(); break;
            case MacMenuCommand.Notifications: ViewModel.ToggleNotificationPanel(); break;
            case MacMenuCommand.AgentDashboard: ToggleAgentDashboard(); break;
            case MacMenuCommand.ZoomPane: surface?.ToggleZoom(); break;
            case MacMenuCommand.EqualizePanes: surface?.EqualizePanes(); break;
            case MacMenuCommand.NextTab: ws?.NextSurface(); break;
            case MacMenuCommand.PreviousTab: ws?.PreviousSurface(); break;
            case MacMenuCommand.JumpToUnread: ViewModel.JumpToLatestUnread(); break;
            case MacMenuCommand.Minimize: WindowState = global::Avalonia.Controls.WindowState.Minimized; break;
            case MacMenuCommand.ZoomWindow:
                WindowState = WindowState == global::Avalonia.Controls.WindowState.Maximized
                    ? global::Avalonia.Controls.WindowState.Normal
                    : global::Avalonia.Controls.WindowState.Maximized;
                break;
            case MacMenuCommand.CommandHistory: OpenCommandHistoryPicker(); break;
            case MacMenuCommand.Logs: OpenLogsWindow(); break;
            case MacMenuCommand.SessionVault: OpenSessionVault(); break;
            case MacMenuCommand.KeyboardShortcuts: OpenShortcutsWindow(); break;
        }
    }

    private void EditCommand(Action<TextBox> onTextBox, Action<TerminalView> onTerminal)
    {
        switch (FocusedElement())
        {
            case TextBox box: onTextBox(box); break;
            case TerminalView terminal: onTerminal(terminal); break;
            default:
                if (FocusedTerminal() is { } focused)
                    onTerminal(focused);
                break;
        }
    }
}
