using Avalonia.Controls;
using Avalonia.Input;
using ShepherdTerm.Avalonia.ViewModels;

namespace ShepherdTerm.Avalonia.Views;

// Tab (surface) context menu and the extra workspace menu items (port of the WPF SurfaceTabBar and
// WorkspaceSidebarItem menus): rename / duplicate / split / close / close others for a tab; new tab,
// accent color and move up/down for a workspace.
public partial class MainWindow
{
    /// <summary>The WPF sidebar's accent presets (name, #AARRGGBB); the name is shown, so the choice never relies on color alone.</summary>
    internal static readonly (string Name, string Hex)[] AccentPresets =
    [
        ("Indigo", "#FF818CF8"), ("Green", "#FF10B981"), ("Amber", "#FFF59E0B"), ("Red", "#FFEF4444"),
        ("Cyan", "#FF06B6D4"), ("Purple", "#FFA855F7"), ("Slate", "#FF64748B"), ("Pink", "#FFEC4899"),
    ];

    /// <summary>Wire-up (coordinator: call from InitializeFeatures).</summary>
    private void InitTabs()
    {
        TabList.ContextRequested += OnTabContextRequested;

        // Toolbar: Main + Stack next to the other layouts (WPF toolbar; the palette has it too).
        var mainStack = new Button { Content = "◧", Classes = { "icon" } };
        ToolTip.SetTip(mainStack, "Layout: Main + Stack");
        global::Avalonia.Automation.AutomationProperties.SetName(mainStack, "Layout: Main + Stack");
        mainStack.Click += (_, _) => ApplyLayout(Core.Models.SplitNode.CreateMainStack());
        Toolbar.Children.Insert(Toolbar.Children.IndexOf(LayoutGridButton) + 1, mainStack);

        // Sidebar: Command Logs and Session Vault (WPF sidebar header buttons), above Settings.
        Button FooterButton(string text, string tip, Action open)
        {
            var button = new Button
            {
                Content = text,
                Classes = { "icon" },
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Left,
            };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => open();
            return button;
        }
        int settingsAt = SidebarFooter.Children.IndexOf(SettingsButton);
        SidebarFooter.Children.Insert(settingsAt, FooterButton("☰  Command Logs", $"Command Logs ({Terminal.Shortcuts.Label("L", shift: true)})", OpenLogsWindow));
        SidebarFooter.Children.Insert(settingsAt + 1, FooterButton("🗄  Session Vault", $"Session Vault ({Terminal.Shortcuts.Label("V", shift: true)})", OpenSessionVault));
    }

    private void OnTabContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not SurfaceViewModel surface || ViewModel.SelectedWorkspace is not { } ws)
            return;
        new ContextMenu { ItemsSource = TabMenuItems(ws, surface) }.Open(e.Source as Control ?? TabList);
        e.Handled = true;
    }

    internal List<object> TabMenuItems(WorkspaceViewModel ws, SurfaceViewModel surface)
    {
        MenuItem Item(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }

        var rename = new MenuItem { Header = "Rename Tab" };
        rename.Click += async (_, _) =>
        {
            if (await TextPrompt.ShowAsync(this, "Rename Tab", "Tab name:", surface.Name) is { Length: > 0 } name)
                surface.Name = name;
        };
        bool several = ws.Surfaces.Count > 1;
        return
        [
            rename,
            Item("Duplicate Tab", () =>
            {
                ws.CreateNewSurface();
                ws.Surfaces[^1].Name = surface.Name + " (copy)";
            }),
            new Separator(),
            Item("Split Right", () => { ws.SelectedSurface = surface; surface.SplitRight(); }),
            Item("Split Down", () => { ws.SelectedSurface = surface; surface.SplitDown(); }),
            new Separator(),
            Item("Close Tab", () => ws.CloseSurface(surface), several),
            Item("Close Other Tabs", () =>
            {
                foreach (var other in ws.Surfaces.Where(s => s != surface).ToList())
                    ws.CloseSurface(other);
            }, several),
        ];
    }

    /// <summary>New tab, accent color and move up/down for the workspace context menu.</summary>
    private void ExtendSidebarWorkspaceMenu(WorkspaceViewModel ws, List<object> items)
    {
        var newTab = new MenuItem { Header = "New Tab" };
        newTab.Click += (_, _) =>
        {
            ViewModel.SelectedWorkspace = ws;
            ws.CreateNewSurface();
        };
        int index = ViewModel.Workspaces.IndexOf(ws);
        var up = new MenuItem { Header = "Move Up", IsEnabled = index > 0 };
        up.Click += (_, _) => ViewModel.MoveWorkspace(ws, index - 1);
        var down = new MenuItem { Header = "Move Down", IsEnabled = index >= 0 && index < ViewModel.Workspaces.Count - 1 };
        down.Click += (_, _) => ViewModel.MoveWorkspace(ws, index + 1);
        items.Add(new Separator());
        items.Add(newTab);
        items.Add(AccentMenu(ws, () => ColorPickerWindow.PickAsync(this, ws.AccentColor, "Workspace accent")));
        items.Add(up);
        items.Add(down);
    }

    /// <summary>"Accent color" submenu: the presets (checked = current) and Custom… (color picker).</summary>
    internal static MenuItem AccentMenu(WorkspaceViewModel ws, Func<Task<string?>> pickCustom)
    {
        var menu = new MenuItem { Header = "Accent Color" };
        var items = new List<object>();
        foreach (var (name, hex) in AccentPresets)
        {
            var item = new MenuItem
            {
                Header = name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = string.Equals(ws.AccentColor, hex, StringComparison.OrdinalIgnoreCase),
                Icon = new Border { Width = 12, Height = 12, CornerRadius = new global::Avalonia.CornerRadius(2), Background = global::Avalonia.Media.Brush.Parse(hex) },
            };
            item.Click += (_, _) => ws.AccentColor = hex;
            items.Add(item);
        }
        var custom = new MenuItem { Header = "Custom…" };
        custom.Click += async (_, _) =>
        {
            if (await pickCustom() is { Length: > 0 } picked)
                ws.AccentColor = picked;
        };
        items.Add(new Separator());
        items.Add(custom);
        menu.ItemsSource = items;
        return menu;
    }
}
