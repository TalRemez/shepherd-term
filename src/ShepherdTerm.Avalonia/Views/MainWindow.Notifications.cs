using System.ComponentModel;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Services;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The notification panel (overlay on the right of the terminal area, primary+I /
/// <see cref="MainViewModel.NotificationPanelVisible"/>) and the OS notifications shown while the
/// window isn't active.
/// </summary>
public partial class MainWindow
{
    private NotificationPanel? _notificationPanel;

    /// <summary>The panel (tests).</summary>
    internal NotificationPanel? NotificationPanel => _notificationPanel;

    /// <summary>Creates the panel in <c>OverlayHost</c> and starts the OS notifications (from the constructor).</summary>
    private void InitNotifications()
    {
        try
        {
            _notificationPanel = new NotificationPanel(ViewModel.Notifications, NotificationLocation)
            {
                IsVisible = ViewModel.NotificationPanelVisible,
            };
            _notificationPanel.CloseRequested += () => ViewModel.NotificationPanelVisible = false;
            _notificationPanel.NavigateRequested += n =>
            {
                ViewModel.NotificationPanelVisible = false;
                PaneNavigator.NavigateTo(ViewModel, n.WorkspaceId, n.SurfaceId, n.PaneId);
                FocusCurrentTerminal();
            };
            OverlayHost.Children.Add(_notificationPanel);
            ViewModel.PropertyChanged += OnNotificationPanelVisibilityChanged;
            DesktopNotifications.Attach(this, ViewModel, ViewModel.Notifications);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Notifications] init failed: {ex}");
        }
    }

    private void OnNotificationPanelVisibilityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.NotificationPanelVisible) || _notificationPanel == null)
            return;
        _notificationPanel.IsVisible = ViewModel.NotificationPanelVisible;
        if (!ViewModel.NotificationPanelVisible)
            FocusCurrentTerminal();
    }

    /// <summary>"workspace / pane" (or the workspace / tab when the pane is gone) for a panel entry.</summary>
    private string? NotificationLocation(TerminalNotification n)
    {
        if (n.PaneId != null && PaneNavigator.PaneLabel(ViewModel, n.PaneId) is { } label)
            return label;
        var workspace = ViewModel.Workspaces.FirstOrDefault(w => w.Workspace.Id == n.WorkspaceId);
        if (workspace == null)
            return null;
        var surface = workspace.Surfaces.FirstOrDefault(s => s.Surface.Id == n.SurfaceId);
        return surface != null ? $"{workspace.Name} / {surface.Name}" : workspace.Name;
    }
}
