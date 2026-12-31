using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;

namespace ShepherdTerm.Avalonia.Controls;

/// <summary>Where the chat panel sends prompts: the selected workspace / tab and its focused pane.</summary>
public interface IAgentChatContext
{
    string WorkspaceId { get; }
    /// <summary>The selected tab ("" when none).</summary>
    string SurfaceId { get; }
    /// <summary>The pane prompts go to (focused pane of the selected tab), null when there is none.</summary>
    AgentPaneContext? CurrentPane();
}

/// <summary>A thread row in the thread picker.</summary>
public sealed record AgentChatThreadItem(string Id, string Title, string Meta);

/// <summary>One message of the selected thread (user / assistant / system / tool / error).</summary>
public sealed class AgentChatMessage
{
    internal readonly StringBuilder Text = new();
    public required string ThreadId { get; init; }
    public required string Role { get; init; }
    public string Header { get; set; } = "";
    public string Meta { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string Content => Text.ToString();

    // Built on first display; a streaming delta only updates ContentBlock.
    internal Border? Element;
    internal TextBlock? HeaderBlock;
    internal SelectableTextBlock? ContentBlock;
    internal TextBlock? MetaBlock;
}

/// <summary>
/// Agent chat (port of the WPF chat panel): thread picker per workspace (new / switch threads, the
/// selected one becomes the focused pane's active thread), the thread's messages (selectable text,
/// role in words and a glyph, never colour alone), a message filter, status / usage / context lines,
/// and the prompt box (Enter sends, Shift+Enter is a new line). Runtime updates arrive on worker
/// threads and are posted to the UI thread; streaming deltas are coalesced and only update the text
/// of the streaming message. The left edge drags the panel's width. Code-only.
/// </summary>
public sealed class AgentChatPanel : Border
{
    public const double DefaultWidth = 380;
    public const double MinPanelWidth = 300;
    public const double MaxPanelWidth = 620;

    private readonly IAgentChatRuntime _runtime;
    private readonly AgentConversationStoreService _store;
    private readonly IAgentChatContext _context;

    private readonly TextBox _threadSearch = new() { PlaceholderText = "Search threads", MinHeight = 26, Padding = new Thickness(6, 3) };
    private readonly ListBox _threadList = new() { Height = 120, Margin = new Thickness(10, 0, 10, 6), BorderThickness = new Thickness(1) };
    private readonly TextBlock _statusText = new() { Text = "Idle", FontSize = 10, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _usageText = new() { Text = "Usage: -", FontSize = 10 };
    private readonly TextBlock _contextText = new() { Text = "Context: -", FontSize = 10, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _messageFilter = new() { PlaceholderText = "Filter messages in this thread", MinHeight = 26, Padding = new Thickness(6, 3) };
    private readonly StackPanel _messagesPanel = new() { Spacing = 0 };
    private readonly ScrollViewer _messagesScroll;
    private readonly TextBox _prompt = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 56,
        MaxHeight = 160,
        PlaceholderText = "Ask the agent (Enter sends, Shift+Enter new line)",
    };
    private readonly Button _sendButton;

    private List<AgentChatThreadItem> _threads = [];
    private List<AgentChatMessage> _messages = [];
    private readonly Dictionary<string, AgentChatMessage> _streamingByThread = new(StringComparer.Ordinal);
    private string? _selectedThreadId;
    private bool _threadsDirty;
    private bool _flushScheduled;
    private bool _scrollScheduled;
    private FontFamily _chatFont = FontFamily.Default;
    private double _chatFontSize = 13;

    private double _dragStartX;
    private double _dragStartWidth;
    private bool _dragging;

    public AgentChatPanel(IAgentChatRuntime runtime, AgentConversationStoreService store, IAgentChatContext context)
    {
        _runtime = runtime;
        _store = store;
        _context = context;
        Width = DefaultWidth;
        Background = SplitPaneHost.Brush("SidebarBackgroundBrush", Color.FromRgb(0x16, 0x16, 0x1E));
        BorderBrush = SplitPaneHost.Brush("BorderBrush", Color.FromRgb(0x2A, 0x2A, 0x3A));
        BorderThickness = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetName(this, "Agent chat");

        // Header
        var title = new TextBlock { Text = "Agent Chat", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Fg };
        var subtitle = new TextBlock { Text = "Persistent threads per pane", FontSize = 10, Foreground = Dim };
        var close = IconButton("✕", "Hide Agent Chat");
        close.Click += (_, _) => CloseRequested?.Invoke();
        var titleGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        titleGrid.Children.Add(new StackPanel { Children = { title, subtitle } });
        Grid.SetColumn(close, 1);
        titleGrid.Children.Add(close);
        var header = new Border
        {
            Child = titleGrid,
            Padding = new Thickness(10, 8),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };

        // Thread search + new + refresh
        var newThread = IconButton("＋", "New thread");
        newThread.Click += (_, _) => CreateNewThread();
        var refresh = IconButton("⟳", "Refresh threads");
        refresh.Click += (_, _) => RefreshThreads();
        AutomationProperties.SetName(_threadSearch, "Search threads");
        var threadBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(10, 8, 10, 6) };
        threadBar.Children.Add(_threadSearch);
        Grid.SetColumn(newThread, 1);
        Grid.SetColumn(refresh, 2);
        threadBar.Children.Add(newThread);
        threadBar.Children.Add(refresh);
        _threadSearch.TextChanged += (_, _) => RefreshThreads();

        // Thread list
        Views.SettingsKit.Compact(_threadList, vertical: 3, horizontal: 6);
        _threadList.BorderBrush = BorderBrush;
        AutomationProperties.SetName(_threadList, "Threads");
        _threadList.ItemTemplate = new FuncDataTemplate<AgentChatThreadItem>((item, _) => item == null
            ? new TextBlock()
            : new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = item.Title, FontSize = _chatFontSize * 0.85, Foreground = Fg, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = item.Meta, FontSize = 10, Foreground = Dim, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            }, supportsRecycling: false);
        _threadList.SelectionChanged += (_, _) => OnThreadSelectionChanged();

        // Status, usage, context, message filter
        _statusText.Foreground = Dim;
        _usageText.Foreground = Dim;
        _contextText.Foreground = Dim;
        AutomationProperties.SetName(_messageFilter, "Filter messages");
        _messageFilter.TextChanged += (_, _) => ApplyMessageFilter();
        var info = new StackPanel
        {
            Margin = new Thickness(10, 0, 10, 6),
            Children = { _statusText, _usageText, _contextText },
        };
        _messageFilter.Margin = new Thickness(0, 6, 0, 0);
        info.Children.Add(_messageFilter);

        // Messages
        _messagesScroll = new ScrollViewer
        {
            Content = _messagesPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 4, 0),
        };
        var messagesBorder = new Border
        {
            Child = _messagesScroll,
            Margin = new Thickness(10, 0, 10, 8),
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            Background = SplitPaneHost.Brush("SurfaceBrush", Color.FromRgb(0x14, 0x14, 0x20)),
        };
        AutomationProperties.SetName(_messagesScroll, "Messages");

        // Prompt + send
        AutomationProperties.SetName(_prompt, "Agent prompt");
        _prompt.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        _sendButton = new Button { Content = "Send", Padding = new Thickness(12, 6), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
        _sendButton.Background = SplitPaneHost.Brush("AccentBrush", Color.FromRgb(0x81, 0x8C, 0xF8));
        _sendButton.Foreground = Brushes.White;
        _sendButton.Click += (_, _) => SendPrompt();
        var promptGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 0, 10, 10) };
        promptGrid.Children.Add(_prompt);
        Grid.SetColumn(_sendButton, 1);
        promptGrid.Children.Add(_sendButton);

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(threadBar, Dock.Top);
        DockPanel.SetDock(_threadList, Dock.Top);
        DockPanel.SetDock(info, Dock.Top);
        DockPanel.SetDock(promptGrid, Dock.Bottom);
        var content = new DockPanel { LastChildFill = true, Children = { header, threadBar, _threadList, info, promptGrid, messagesBorder } };

        // Left edge: drag to resize.
        var grip = new Border { Width = 5, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeWestEast) };
        ToolTip.SetTip(grip, "Drag to resize");
        grip.PointerPressed += OnGripPressed;
        grip.PointerMoved += OnGripMoved;
        grip.PointerReleased += (_, e) => { _dragging = false; e.Pointer.Capture(null); };
        DockPanel.SetDock(grip, Dock.Left);
        Child = new DockPanel { LastChildFill = true, Children = { grip, content } };

        _runtime.RuntimeUpdated += update => Dispatcher.UIThread.Post(() => OnRuntimeUpdate(update));
        _store.StoreChanged += () => Dispatcher.UIThread.Post(OnStoreChanged);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && _threadsDirty)
                RefreshThreads();
        };
    }

    /// <summary>The close (X) button was clicked.</summary>
    public event Action? CloseRequested;

    // ── Test / host accessors ────────────────────────────────────

    public TextBox PromptBox => _prompt;
    public TextBox ThreadSearchBox => _threadSearch;
    public TextBox MessageFilterBox => _messageFilter;
    public ListBox ThreadList => _threadList;
    public Button SendButton => _sendButton;
    public string StatusText => _statusText.Text ?? "";
    public string UsageText => _usageText.Text ?? "";
    public string ContextText => _contextText.Text ?? "";
    public string? SelectedThreadId => _selectedThreadId;
    /// <summary>All messages of the selected thread, in order.</summary>
    public IReadOnlyList<AgentChatMessage> Messages => _messages;
    /// <summary>The messages shown (after the filter), in order.</summary>
    public IReadOnlyList<AgentChatMessage> VisibleMessages =>
        _messagesPanel.Children.Select(c => (AgentChatMessage)c.Tag!).ToList();
    public FontFamily ChatFont => _chatFont;
    public double ChatFontSize => _chatFontSize;

    /// <summary>The selected workspace / tab / pane changed: reload the thread list (now, or when shown).</summary>
    public void OnContextChanged()
    {
        if (IsVisible) RefreshThreads();
        else _threadsDirty = true;
    }

    private void OnStoreChanged()
    {
        if (IsVisible) RefreshThreads();
        else _threadsDirty = true;
    }

    public void FocusPrompt() => _prompt.Focus();

    /// <summary>Chat font from Settings → Agent (falls back to the terminal font), size 9–28.</summary>
    public void ApplySettings(ShepherdSettings settings)
    {
        var agent = settings.Agent ?? new AgentSettings();
        var family = string.IsNullOrWhiteSpace(agent.ChatFontFamily) ? settings.FontFamily : agent.ChatFontFamily.Trim();
        try { _chatFont = new FontFamily(string.IsNullOrWhiteSpace(family) ? "Cascadia Code" : family); }
        catch (Exception) { _chatFont = new FontFamily("Cascadia Code"); }
        _chatFontSize = Math.Clamp(agent.ChatFontSize, 9, 28);
        foreach (var control in new TemplatedControl[] { _threadList, _prompt, _threadSearch, _messageFilter })
        {
            control.FontFamily = _chatFont;
            control.FontSize = _chatFontSize;
        }
        foreach (var message in _messages)
            ApplyFont(message);
    }

    // ── Threads ──────────────────────────────────────────────────

    public void RefreshThreads()
    {
        _threadsDirty = false;
        var workspaceId = _context.WorkspaceId;
        var query = _threadSearch.Text?.Trim() ?? "";
        // Keep history stable across pane/tab changes: the list is workspace-wide.
        IReadOnlyList<AgentConversationThread> threads = query.Length == 0
            ? _store.GetThreads(workspaceId, surfaceId: "", paneId: "")
            : _store.SearchThreads(workspaceId, surfaceId: "", paneId: "", query: query);
        if (threads.Count == 0 && workspaceId.Length > 0)
        {
            // Last resort: the agent history of every workspace.
            threads = query.Length == 0
                ? _store.GetThreads(workspaceId: "", surfaceId: "", paneId: "")
                : _store.SearchThreads(workspaceId: "", surfaceId: "", paneId: "", query: query);
        }

        _threads = threads
            .Select(t => new AgentChatThreadItem(t.Id, t.Title,
                $"{t.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {t.MessageCount} msg · tok {t.TotalTokens}"))
            .ToList();
        _threadList.ItemsSource = _threads;

        var preferred = _selectedThreadId;
        if (string.IsNullOrWhiteSpace(preferred) && _context.CurrentPane() is { } pane)
            preferred = _runtime.GetActiveThreadId(workspaceId, pane.SurfaceId, pane.PaneId);
        if (string.IsNullOrWhiteSpace(preferred))
            preferred = _threads.FirstOrDefault()?.Id;

        var match = preferred == null ? null : _threads.FirstOrDefault(t => t.Id == preferred);
        if (match != null)
        {
            bool switched = _selectedThreadId != match.Id;
            _selectedThreadId = match.Id;
            if ((_threadList.SelectedItem as AgentChatThreadItem)?.Id != match.Id)
                _threadList.SelectedItem = match;
            if (switched || !IsThreadLoaded(match.Id))
                LoadMessages(match.Id);
        }
        else if (_messages.Count == 0)
        {
            // Keep the loaded messages when a search hides the selected thread.
            LoadMessages("");
        }
    }

    private bool IsThreadLoaded(string threadId) => _messages.Count > 0 && _messages.All(m => m.ThreadId == threadId);

    private void SelectThread(string threadId)
    {
        var match = _threads.FirstOrDefault(t => t.Id == threadId);
        if (match == null)
            return;
        bool switched = _selectedThreadId != match.Id;
        _selectedThreadId = match.Id;
        if ((_threadList.SelectedItem as AgentChatThreadItem)?.Id != match.Id)
            _threadList.SelectedItem = match;
        if (switched || !IsThreadLoaded(match.Id))
            LoadMessages(match.Id);
    }

    private void OnThreadSelectionChanged()
    {
        if (_threadList.SelectedItem is not AgentChatThreadItem selected)
            return;
        bool switched = _selectedThreadId != selected.Id;
        _selectedThreadId = selected.Id;
        if (_context.CurrentPane() is { } pane)
            _runtime.SetActiveThreadId(_context.WorkspaceId, pane.SurfaceId, pane.PaneId, selected.Id);
        if (switched || !IsThreadLoaded(selected.Id))
            LoadMessages(selected.Id);
    }

    public void CreateNewThread()
    {
        if (_context.CurrentPane() is not { } pane)
        {
            _statusText.Text = "No active pane selected";
            return;
        }
        var thread = _store.CreateThread(_context.WorkspaceId, pane.SurfaceId, pane.PaneId, SettingsService.Current.Agent.AgentName);
        _runtime.SetActiveThreadId(_context.WorkspaceId, pane.SurfaceId, pane.PaneId, thread.Id);
        _selectedThreadId = thread.Id;
        RefreshThreads();
        SelectThread(thread.Id);
        _statusText.Text = "New thread created";
    }

    // ── Messages ─────────────────────────────────────────────────

    private void LoadMessages(string threadId)
    {
        _messages = [];
        _messagesPanel.Children.Clear();
        if (string.IsNullOrWhiteSpace(threadId))
            return;
        _streamingByThread.Remove(threadId);
        foreach (var m in _store.GetMessages(threadId, 2000))
        {
            var role = string.IsNullOrWhiteSpace(m.Role) ? "user" : m.Role.Trim().ToLowerInvariant();
            role = role is "assistant" or "system" or "error" or "tool" ? role : "user";
            var meta = m.TotalTokens > 0
                ? $"{m.CreatedAtUtc.ToLocalTime():HH:mm:ss} · tok {m.TotalTokens}"
                : $"{m.CreatedAtUtc.ToLocalTime():HH:mm:ss}";
            if (m.InputTokens > 0 || m.OutputTokens > 0)
                meta = $"{meta} · in {m.InputTokens} / out {m.OutputTokens}";
            if (!string.IsNullOrWhiteSpace(m.Provider) || !string.IsNullOrWhiteSpace(m.Model))
                meta = $"{meta} · {m.Provider}/{m.Model}".TrimEnd('/');
            var message = new AgentChatMessage
            {
                ThreadId = threadId,
                Role = role,
                Header = HeaderFor(role, m.CreatedAtUtc),
                Meta = meta,
                CreatedAtUtc = m.CreatedAtUtc,
            };
            message.Text.Append(m.Content);
            _messages.Add(message);
        }
        ApplyMessageFilter();
        ScrollToBottom();
    }

    private static string HeaderFor(string role, DateTime createdAtUtc) =>
        $"{role} · {createdAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

    private string FilterQuery => _messageFilter.Text?.Trim() ?? "";

    private static bool Matches(AgentChatMessage message, string query) =>
        query.Length == 0
        || message.Content.Contains(query, StringComparison.OrdinalIgnoreCase)
        || message.Header.Contains(query, StringComparison.OrdinalIgnoreCase)
        || message.Meta.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void ApplyMessageFilter()
    {
        var query = FilterQuery;
        _messagesPanel.Children.Clear();
        foreach (var message in _messages)
            if (Matches(message, query))
                _messagesPanel.Children.Add(ElementFor(message));
    }

    private void AppendMessage(string role, string content, DateTime createdAtUtc, string meta, string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId) || _selectedThreadId != threadId)
            return;
        // The store's reload and the runtime's echo can both deliver the same message.
        var last = _messages.LastOrDefault();
        if (last != null && last.ThreadId == threadId && string.Equals(last.Role, role, StringComparison.OrdinalIgnoreCase)
            && last.Content.Trim() == (content ?? "").Trim() && Math.Abs((last.CreatedAtUtc - createdAtUtc).TotalSeconds) < 3)
            return;

        var message = new AgentChatMessage
        {
            ThreadId = threadId,
            Role = role,
            Header = HeaderFor(role, createdAtUtc),
            Meta = string.IsNullOrWhiteSpace(meta) ? createdAtUtc.ToLocalTime().ToString("HH:mm:ss") : meta,
            CreatedAtUtc = createdAtUtc,
        };
        message.Text.Append(content);
        _messages.Add(message);
        if (Matches(message, FilterQuery))
            _messagesPanel.Children.Add(ElementFor(message));
        ScrollToBottom();
    }

    private void AppendAssistantDelta(string threadId, string delta)
    {
        if (string.IsNullOrWhiteSpace(threadId) || _selectedThreadId != threadId)
            return;
        if (!_streamingByThread.TryGetValue(threadId, out var message))
        {
            message = new AgentChatMessage
            {
                ThreadId = threadId,
                Role = "assistant",
                Header = HeaderFor("assistant", DateTime.UtcNow),
                Meta = "streaming...",
                CreatedAtUtc = DateTime.UtcNow,
            };
            _streamingByThread[threadId] = message;
            _messages.Add(message);
            if (Matches(message, FilterQuery))
                _messagesPanel.Children.Add(ElementFor(message));
        }
        message.Text.Append(delta);
        ScheduleStreamingFlush();
    }

    /// <summary>Deltas arrive one dispatcher job each; the text block is updated once per batch.</summary>
    private void ScheduleStreamingFlush()
    {
        if (_flushScheduled)
            return;
        _flushScheduled = true;
        Dispatcher.UIThread.Post(FlushStreaming, DispatcherPriority.Background);
    }

    private void FlushStreaming()
    {
        if (!_flushScheduled)
            return;
        _flushScheduled = false;
        var query = FilterQuery;
        foreach (var message in _streamingByThread.Values)
        {
            if (message.ContentBlock != null)
                message.ContentBlock.Text = message.Content;
            if (query.Length > 0)
            {
                bool visible = message.Element?.Parent == _messagesPanel;
                bool matches = Matches(message, query);
                if (matches && !visible)
                    _messagesPanel.Children.Add(ElementFor(message));
                else if (!matches && visible)
                    _messagesPanel.Children.Remove(message.Element!);
            }
        }
        ScrollToBottom();
    }

    private void FinalizeAssistantMessage(string threadId, string finalText, DateTime createdAtUtc, string meta)
    {
        if (string.IsNullOrWhiteSpace(threadId) || _selectedThreadId != threadId)
            return;
        FlushStreaming();
        if (_streamingByThread.Remove(threadId, out var message))
        {
            message.Header = HeaderFor("assistant", createdAtUtc);
            if (!string.IsNullOrWhiteSpace(finalText))
            {
                message.Text.Clear();
                message.Text.Append(finalText);
            }
            message.Meta = meta;
            message.CreatedAtUtc = createdAtUtc;
            UpdateElement(message);
        }
        else
        {
            message = new AgentChatMessage
            {
                ThreadId = threadId,
                Role = "assistant",
                Header = HeaderFor("assistant", createdAtUtc),
                Meta = meta,
                CreatedAtUtc = createdAtUtc,
            };
            message.Text.Append(finalText);
            _messages.Add(message);
            if (Matches(message, FilterQuery))
                _messagesPanel.Children.Add(ElementFor(message));
        }
        if (FilterQuery.Length > 0)
            ApplyMessageFilter();
        ScrollToBottom();
    }

    private void ScrollToBottom()
    {
        if (_scrollScheduled)
            return;
        _scrollScheduled = true;
        // After layout, so the extent includes the new text.
        Dispatcher.UIThread.Post(() =>
        {
            _scrollScheduled = false;
            _messagesScroll.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    // ── Runtime updates (UI thread) ──────────────────────────────

    /// <summary>One runtime update, on the UI thread (the constructor posts them here).</summary>
    public void OnRuntimeUpdate(AgentRuntimeUpdate update)
    {
        if (update.WorkspaceId != _context.WorkspaceId || update.SurfaceId != _context.SurfaceId)
            return;
        if (update.Type != AgentRuntimeUpdateType.AssistantDelta)
            FlushStreaming();

        if (!string.IsNullOrWhiteSpace(update.ThreadId) && _selectedThreadId != update.ThreadId)
        {
            _selectedThreadId = update.ThreadId;
            SelectThread(update.ThreadId);
        }

        switch (update.Type)
        {
            case AgentRuntimeUpdateType.ThreadChanged:
                RefreshThreads();
                break;
            case AgentRuntimeUpdateType.UserMessage:
                AppendMessage("user", update.Message, update.CreatedAtUtc, "-", update.ThreadId);
                _statusText.Text = "User message sent";
                break;
            case AgentRuntimeUpdateType.AssistantDelta:
                AppendAssistantDelta(update.ThreadId, update.Message);
                _statusText.Text = "Streaming response...";
                break;
            case AgentRuntimeUpdateType.AssistantCompleted:
                FinalizeAssistantMessage(update.ThreadId, update.Message, update.CreatedAtUtc,
                    $"usage in:{update.InputTokens} out:{update.OutputTokens} total:{update.TotalTokens} · {update.Provider}/{update.Model}");
                _usageText.Text = $"Usage: in {update.InputTokens} · out {update.OutputTokens} · total {update.TotalTokens}";
                _contextText.Text = ContextLine(update, withCompaction: false);
                _statusText.Text = "Response completed";
                RefreshThreads();
                break;
            case AgentRuntimeUpdateType.ContextMetrics:
                _contextText.Text = ContextLine(update, withCompaction: true);
                break;
            case AgentRuntimeUpdateType.Error:
                AppendMessage("error", update.Message, update.CreatedAtUtc, "error", update.ThreadId);
                _statusText.Text = $"Error: {update.Message}";
                break;
            case AgentRuntimeUpdateType.Status:
                _statusText.Text = string.IsNullOrWhiteSpace(update.Message) ? "Idle" : update.Message;
                break;
        }
    }

    private static string ContextLine(AgentRuntimeUpdate update, bool withCompaction) =>
        update.ContextBudgetTokens > 0
            ? $"Context: {update.EstimatedContextTokens}/{update.ContextBudgetTokens} tokens"
              + (update.ContextNeedsCompaction ? " (near limit)" : "")
              + (withCompaction && update.CompactionApplied ? " · compacted" : "")
            : "Context: -";

    // ── Prompt ───────────────────────────────────────────────────

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (e.KeyModifiers & KeyModifiers.Shift) != 0)
            return;
        e.Handled = true;
        SendPrompt();
    }

    /// <summary>Sends the prompt box to the focused pane's thread (creates a thread when none is selected).</summary>
    public void SendPrompt()
    {
        var prompt = _prompt.Text?.Trim() ?? "";
        if (prompt.Length == 0)
            return;
        if (_context.CurrentPane() is not { } pane)
        {
            _statusText.Text = "No active pane selected";
            return;
        }

        var workspaceId = _context.WorkspaceId;
        var threadId = _selectedThreadId;
        if (string.IsNullOrWhiteSpace(threadId))
        {
            threadId = _store.CreateThread(workspaceId, pane.SurfaceId, pane.PaneId, SettingsService.Current.Agent.AgentName).Id;
            _selectedThreadId = threadId;
        }
        _runtime.SetActiveThreadId(workspaceId, pane.SurfaceId, pane.PaneId, threadId);

        if (!_runtime.TrySendChatPrompt(prompt, pane, threadId))
        {
            _statusText.Text = "Agent did not accept the prompt";
            return;
        }
        _prompt.Text = "";
        _statusText.Text = "Prompt sent";
        RefreshThreads();
        SelectThread(threadId);
    }

    // ── Message elements ─────────────────────────────────────────

    private Border ElementFor(AgentChatMessage message)
    {
        if (message.Element != null)
            return message.Element;

        message.HeaderBlock = new TextBlock { FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis };
        message.ContentBlock = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Fg };
        message.MetaBlock = new TextBlock { FontSize = 10, Foreground = Dim, TextWrapping = TextWrapping.Wrap };
        var copy = new MenuItem { Header = "Copy message" };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(message.Content);
        };
        message.ContentBlock.ContextMenu = new ContextMenu { ItemsSource = new object[] { copy } };

        var (glyph, accent) = RoleStyle(message.Role);
        message.Element = new Border
        {
            Tag = message,
            Margin = new Thickness(4, 3),
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0x1A, 0x1A, 0x2E)),
            BorderBrush = accent,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Child = new StackPanel { Children = { message.HeaderBlock, message.ContentBlock, message.MetaBlock } },
        };
        message.HeaderBlock.Foreground = message.Role == "error" ? accent : Dim;
        message.HeaderBlock.Tag = glyph;
        UpdateElement(message);
        ApplyFont(message);
        return message.Element;
    }

    private static void UpdateElement(AgentChatMessage message)
    {
        if (message.Element == null)
            return;
        message.HeaderBlock!.Text = $"{message.HeaderBlock.Tag} {message.Header}";
        message.ContentBlock!.Text = message.Content;
        message.MetaBlock!.Text = message.Meta;
        AutomationProperties.SetName(message.Element, message.Header);
    }

    private void ApplyFont(AgentChatMessage message)
    {
        if (message.ContentBlock == null)
            return;
        message.ContentBlock.FontFamily = _chatFont;
        message.ContentBlock.FontSize = _chatFontSize;
    }

    /// <summary>Role glyph + accent (the glyph and the header's role word carry the meaning; colour only helps).</summary>
    private static (string Glyph, IBrush Accent) RoleStyle(string role) => role switch
    {
        "assistant" => ("◆", new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE))),
        "error" => ("!", new SolidColorBrush(Color.FromRgb(0xFB, 0x92, 0x3C))),
        "system" => ("≡", Dim),
        "tool" => ("⚙", new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15))),
        _ => ("›", SplitPaneHost.Brush("AccentBrush", Color.FromRgb(0x81, 0x8C, 0xF8))),
    };

    // ── Resize grip ──────────────────────────────────────────────

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragging = true;
        _dragStartX = e.GetPosition(top).X;
        _dragStartWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        e.Pointer.Capture((IInputElement?)sender);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging || TopLevel.GetTopLevel(this) is not { } top)
            return;
        // Measured against the window: the grip itself moves with the panel's width.
        var delta = e.GetPosition(top).X - _dragStartX;
        Width = Math.Clamp(_dragStartWidth - delta, MinPanelWidth, MaxPanelWidth);
        WidthChanged?.Invoke(Width);
    }

    /// <summary>The user dragged the panel to a new width.</summary>
    public event Action<double>? WidthChanged;

    private static Button IconButton(string glyph, string tooltip)
    {
        var button = FlatButton.Create(glyph, Dim, SplitPaneHost.Brush("SidebarItemHoverBrush", Color.FromRgb(0x22, 0x22, 0x30)), 12, new Thickness(6, 3, 6, 3));
        button.Margin = new Thickness(4, 0, 0, 0);
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static IBrush Fg => SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE4, 0xE4, 0xEF));
    private static IBrush Dim => SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9A, 0x9A, 0xB0));
}
