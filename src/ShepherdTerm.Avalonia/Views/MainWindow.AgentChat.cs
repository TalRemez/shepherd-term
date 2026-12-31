using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.ViewModels;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Agent;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Agent chat (port of the WPF panel): a right-hand column of its own (after the dashboard column),
/// toggled by the toolbar button, primary+Shift+A and the palette entry "Toggle Agent Chat"; shown at
/// startup when <see cref="ShepherdSettings.AgentChatVisibleOnStartup"/>. The runtime is
/// <see cref="AppServices.AgentRuntime"/>; its sterm_* tools go through the app's pipe handler.
/// </summary>
public partial class MainWindow
{
    private AgentChatPanel? _agentChatPanel;
    private Button? _agentChatButton;

    internal bool IsAgentChatVisible => _agentChatPanel?.IsVisible == true;

    /// <summary>The chat panel (tests).</summary>
    internal AgentChatPanel? AgentChatPanel => _agentChatPanel;

    /// <summary>Creates the panel, its column and the toolbar button (from the constructor).</summary>
    private void InitAgentChat()
    {
        try
        {
            AppServices.AgentPipeHandler = ViewModel.HandleAgentPipeCommand;
            _agentChatPanel = new AgentChatPanel(AppServices.AgentRuntime, AppServices.AgentConversations, new ChatContext(this)) { IsVisible = false };
            _agentChatPanel.CloseRequested += () => SetAgentChatVisible(false);
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            Grid.SetColumn(_agentChatPanel, RootGrid.ColumnDefinitions.Count - 1);
            RootGrid.Children.Add(_agentChatPanel);

            _agentChatButton = new Button { Content = "✉", Name = "AgentChatButton" };
            _agentChatButton.Classes.Add("icon");
            ToolTip.SetTip(_agentChatButton, $"Toggle Agent Chat ({Shortcuts.Label("A", shift: true)})");
            AutomationProperties.SetName(_agentChatButton, "Toggle Agent Chat");
            _agentChatButton.Click += (_, _) => ToggleAgentChat();
            Toolbar.Children.Add(_agentChatButton);

            _agentChatPanel.ApplySettings(SettingsService.Current);
            SettingsService.SettingsChanged += () => Dispatcher.UIThread.Post(() => _agentChatPanel.ApplySettings(SettingsService.Current));
            ViewModel.PropertyChanged += OnAgentChatContextChanged;
            Closed += (_, _) => AppServices.AgentRuntime.Dispose();

            SetAgentChatVisible(SettingsService.Current.AgentChatVisibleOnStartup, focusPrompt: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AgentChat] init failed: {ex}");
        }
    }

    private void OnAgentChatContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedWorkspace))
            _agentChatPanel?.OnContextChanged();
    }

    /// <summary>primary+Shift+A toggles the chat (on macOS Cmd+Shift+A; Ctrl+Shift+A stays with the shell).</summary>
    private bool AgentChatShortcut(Key key, bool primary, bool shift, bool alt)
    {
        if (!primary || !shift || alt || key != Key.A)
            return false;
        ToggleAgentChat();
        return true;
    }

    internal void ToggleAgentChat() => SetAgentChatVisible(!IsAgentChatVisible);

    internal void SetAgentChatVisible(bool visible, bool focusPrompt = true)
    {
        if (_agentChatPanel == null)
            return;
        _agentChatPanel.IsVisible = visible;
        if (_agentChatButton != null)
            _agentChatButton.Foreground = SplitPaneHost.Brush(visible ? "AccentBrush" : "ForegroundDimBrush", Colors.Gray);
        if (visible)
        {
            _agentChatPanel.RefreshThreads();
            if (focusPrompt)
                _agentChatPanel.FocusPrompt();
        }
        else if (focusPrompt)
        {
            FocusCurrentTerminal();
        }
    }

    /// <summary>Command palette entry, same label as WPF ("Toggle Agent Chat"; scripts use <c>sterm palette run</c>).</summary>
    internal IEnumerable<PaletteEntry> AgentChatPaletteItems() =>
    [
        new("Toggle Agent Chat", "View", Shortcuts.Label("A", shift: true), ToggleAgentChat),
    ];

    /// <summary>The selected workspace, its selected tab and that tab's focused pane (else its first pane).</summary>
    private sealed class ChatContext(MainWindow window) : IAgentChatContext
    {
        public string WorkspaceId => window.ViewModel.SelectedWorkspace?.Workspace.Id ?? "";
        public string SurfaceId => window.CurrentSurface?.Surface.Id ?? "";

        public AgentPaneContext? CurrentPane()
        {
            var surface = window.CurrentSurface;
            if (surface == null)
                return null;
            var paneId = surface.FocusedPaneId;
            if (string.IsNullOrWhiteSpace(paneId))
                paneId = surface.PaneIds.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(paneId))
                return null;
            var session = surface.GetSession(paneId);
            return new AgentPaneContext
            {
                WorkspaceId = WorkspaceId,
                SurfaceId = surface.Surface.Id,
                PaneId = paneId,
                WorkingDirectory = session?.WorkingDirectory,
                WriteToPane = text =>
                {
                    if (!string.IsNullOrWhiteSpace(text))
                        session?.Write(text);
                },
            };
        }
    }
}
