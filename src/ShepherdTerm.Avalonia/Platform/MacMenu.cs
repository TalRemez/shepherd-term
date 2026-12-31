using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;

namespace ShepherdTerm.Avalonia.Platform;

/// <summary>The commands of the macOS menu bar (MainWindow runs them).</summary>
public enum MacMenuCommand
{
    About,
    Settings,
    HideApp,
    HideOthers,
    ShowAll,
    Quit,
    NewWorkspace,
    NewTab,
    SplitRight,
    SplitDown,
    RenameWorkspace,
    ClosePane,
    CloseWorkspace,
    Copy,
    Paste,
    SelectAll,
    ClearTerminal,
    Find,
    FindAllPanes,
    CommandPalette,
    ToggleSidebar,
    Notifications,
    AgentDashboard,
    ZoomPane,
    EqualizePanes,
    NextTab,
    PreviousTab,
    JumpToUnread,
    Minimize,
    ZoomWindow,
    CommandHistory,
    Logs,
    SessionVault,
    KeyboardShortcuts,
}

/// <summary>One menu entry: a command with its key equivalent (Cmd + <see cref="Key"/>), or a separator.</summary>
public sealed record MacMenuItem(string Header, MacMenuCommand? Command, Key? Key = null, bool Shift = false, bool Alt = false)
{
    public static MacMenuItem Separator { get; } = new("-", null);
    public bool IsSeparator => Command == null;

    /// <summary>The key equivalent: always Cmd (Ctrl chords belong to the shell).</summary>
    public KeyGesture? Gesture => Key is { } key
        ? new KeyGesture(key, KeyModifiers.Meta | (Shift ? KeyModifiers.Shift : 0) | (Alt ? KeyModifiers.Alt : 0))
        : null;
}

public sealed record MacMenu(string Title, IReadOnlyList<MacMenuItem> Items);

/// <summary>
/// The macOS menu bar, as data (tested on every OS) plus its conversion to Avalonia's
/// <see cref="NativeMenu"/>. Key equivalents: a menu key equivalent takes the key before the window
/// sees it, so an item only gets one when it runs the same action the window's shortcut table does
/// (Cmd+T, Cmd+D, Cmd+Shift+P…) or a Mac-standard one the window doesn't have (Cmd+Q/H/M/A/K/F);
/// <see cref="MenuShortcutGate"/> makes sure that if both the menu and the window react to one
/// key press, the action runs once. Only Cmd chords: every Ctrl chord goes to the shell.
/// Command History (Cmd+Option+H in the window) has no key equivalent in the menu because
/// "Hide Others" owns Cmd+Option+H on macOS.
/// </summary>
public static class MacMenuModel
{
    public const string AppName = "Shepherd Term";

    /// <summary>The application menu (the bold "Shepherd Term" menu).</summary>
    public static MacMenu AppMenu { get; } = new(AppName,
    [
        new($"About {AppName}", MacMenuCommand.About),
        MacMenuItem.Separator,
        new("Settings…", MacMenuCommand.Settings, Key.OemComma),
        MacMenuItem.Separator,
        new($"Hide {AppName}", MacMenuCommand.HideApp, Key.H),
        new("Hide Others", MacMenuCommand.HideOthers, Key.H, Alt: true),
        new("Show All", MacMenuCommand.ShowAll),
        MacMenuItem.Separator,
        new($"Quit {AppName}", MacMenuCommand.Quit, Key.Q),
    ]);

    /// <summary>The menus after the application menu (on the main window).</summary>
    public static IReadOnlyList<MacMenu> WindowMenus { get; } =
    [
        new("Shell",
        [
            new("New Workspace", MacMenuCommand.NewWorkspace, Key.N),
            new("New Tab", MacMenuCommand.NewTab, Key.T),
            MacMenuItem.Separator,
            new("Split Right", MacMenuCommand.SplitRight, Key.D),
            new("Split Down", MacMenuCommand.SplitDown, Key.D, Shift: true),
            MacMenuItem.Separator,
            new("Rename Workspace…", MacMenuCommand.RenameWorkspace, Key.R, Shift: true),
            MacMenuItem.Separator,
            new("Close Pane", MacMenuCommand.ClosePane, Key.W),
            new("Close Workspace", MacMenuCommand.CloseWorkspace, Key.W, Shift: true),
        ]),
        new("Edit",
        [
            new("Copy", MacMenuCommand.Copy, Key.C),
            new("Paste", MacMenuCommand.Paste, Key.V),
            new("Select All", MacMenuCommand.SelectAll, Key.A),
            MacMenuItem.Separator,
            new("Clear Terminal", MacMenuCommand.ClearTerminal, Key.K),
            MacMenuItem.Separator,
            new("Find…", MacMenuCommand.Find, Key.F),
            new("Find in All Panes…", MacMenuCommand.FindAllPanes, Key.F, Alt: true),
        ]),
        new("View",
        [
            new("Command Palette…", MacMenuCommand.CommandPalette, Key.P, Shift: true),
            MacMenuItem.Separator,
            new("Toggle Sidebar", MacMenuCommand.ToggleSidebar, Key.B),
            new("Notifications", MacMenuCommand.Notifications, Key.I),
            new("Agent Dashboard", MacMenuCommand.AgentDashboard, Key.G, Shift: true),
            MacMenuItem.Separator,
            new("Zoom Pane", MacMenuCommand.ZoomPane, Key.Z, Shift: true),
            new("Equalize Panes", MacMenuCommand.EqualizePanes),
            MacMenuItem.Separator,
            new("Next Tab", MacMenuCommand.NextTab, Key.OemCloseBrackets, Shift: true),
            new("Previous Tab", MacMenuCommand.PreviousTab, Key.OemOpenBrackets, Shift: true),
            new("Jump to Latest Unread", MacMenuCommand.JumpToUnread, Key.U, Shift: true),
        ]),
        new("Window",
        [
            new("Minimize", MacMenuCommand.Minimize, Key.M),
            new("Zoom", MacMenuCommand.ZoomWindow),
            MacMenuItem.Separator,
            new("Command History…", MacMenuCommand.CommandHistory),
            new("Logs", MacMenuCommand.Logs, Key.L, Shift: true),
            new("Session Vault", MacMenuCommand.SessionVault, Key.V, Shift: true),
        ]),
        new("Help",
        [
            new("Keyboard Shortcuts", MacMenuCommand.KeyboardShortcuts),
        ]),
    ];

    /// <summary>
    /// Builds the native menu. <paramref name="run"/> gets the command when an item is chosen (by
    /// click or key equivalent); items with a key equivalent go through <paramref name="gate"/>.
    /// </summary>
    public static NativeMenu ToNativeMenu(IEnumerable<MacMenu> menus, Action<MacMenuCommand> run, MenuShortcutGate gate)
    {
        var bar = new NativeMenu();
        foreach (var menu in menus)
            bar.Items.Add(new NativeMenuItem(menu.Title) { Menu = ToNativeItems(menu, run, gate) });
        return bar;
    }

    /// <summary>The items of one menu (the application menu is set as a flat list).</summary>
    public static NativeMenu ToNativeItems(MacMenu menu, Action<MacMenuCommand> run, MenuShortcutGate gate)
    {
        var native = new NativeMenu();
        foreach (var item in menu.Items)
        {
            if (item.IsSeparator)
            {
                native.Items.Add(new NativeMenuItemSeparator());
                continue;
            }
            var command = item.Command!.Value;
            var gesture = item.Gesture;
            var nativeItem = new NativeMenuItem(item.Header) { Gesture = gesture };
            nativeItem.Click += (_, _) =>
            {
                if (gesture == null || gate.MenuShouldRun(gesture.Key, gesture.KeyModifiers))
                    run(command);
            };
            native.Items.Add(nativeItem);
        }
        return native;
    }
}

/// <summary>
/// Runs a shortcut once when both the macOS menu (key equivalent) and the window's key handling
/// see the same key press: whichever comes first runs it, the other one skips it if it arrives
/// within <see cref="Window"/>. Which comes first depends on AppKit and Avalonia's key-equivalent
/// routing; the gate makes the app independent of it. UI thread only.
/// </summary>
public sealed class MenuShortcutGate(Func<long>? clock = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);
    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private (Key Key, KeyModifiers Modifiers, long At)? _keyboard;
    private (Key Key, KeyModifiers Modifiers, long At)? _menu;

    private bool Recent(long at) => (_clock() - at) * 1000.0 / Stopwatch.Frequency < Window.TotalMilliseconds;

    /// <summary>The window (or a pane) handled this Cmd chord.</summary>
    public void KeyboardHandled(Key key, KeyModifiers modifiers) => _keyboard = (key, modifiers, _clock());

    /// <summary>A menu item with this key equivalent was chosen: false when the keyboard just ran it.</summary>
    public bool MenuShouldRun(Key key, KeyModifiers modifiers)
    {
        if (_keyboard is { } k && k.Key == key && k.Modifiers == modifiers && Recent(k.At))
        {
            _keyboard = null;
            return false;
        }
        _menu = (key, modifiers, _clock());
        return true;
    }

    /// <summary>The window sees a key: true when the menu just ran it (the window must skip it).</summary>
    public bool KeyboardShouldSkip(Key key, KeyModifiers modifiers)
    {
        if (_menu is { } m && m.Key == key && m.Modifiers == modifiers && Recent(m.At))
        {
            _menu = null;
            return true;
        }
        return false;
    }
}
