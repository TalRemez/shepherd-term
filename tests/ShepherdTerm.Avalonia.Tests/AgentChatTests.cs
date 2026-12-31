using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using FluentAssertions;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Avalonia.Terminal;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>
/// The agent chat panel against a fake runtime (no provider, no network) and a conversation store in
/// a temp folder: runtime updates render, streaming deltas append to one message, the filter, Enter
/// sends; plus the pane "/agent …" interception and the Settings → Agent chat cards.
/// </summary>
public sealed class AgentChatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-agentchat-tests-" + Guid.NewGuid().ToString("N"));

    public AgentChatTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeRuntime : IAgentChatRuntime
    {
        public event Action<AgentRuntimeUpdate>? RuntimeUpdated;
        public List<(string Prompt, AgentPaneContext Context, string? ThreadId)> Sent { get; } = [];
        public Dictionary<string, string> Active { get; } = [];
        public bool Accept { get; set; } = true;

        public bool TrySendChatPrompt(string prompt, AgentPaneContext context, string? threadId = null)
        {
            Sent.Add((prompt, context, threadId));
            return Accept;
        }

        public string? GetActiveThreadId(string workspaceId, string surfaceId, string paneId) =>
            Active.GetValueOrDefault($"{workspaceId}:{surfaceId}:{paneId}");

        public void SetActiveThreadId(string workspaceId, string surfaceId, string paneId, string threadId) =>
            Active[$"{workspaceId}:{surfaceId}:{paneId}"] = threadId;

        public void Raise(AgentRuntimeUpdate update) => RuntimeUpdated?.Invoke(update);
    }

    private sealed class FakeContext : IAgentChatContext
    {
        public string WorkspaceId { get; set; } = "ws1";
        public string SurfaceId { get; set; } = "tab1";
        public List<string> Written { get; } = [];

        public AgentPaneContext? CurrentPane() => new()
        {
            WorkspaceId = WorkspaceId,
            SurfaceId = SurfaceId,
            PaneId = "pane1",
            WorkingDirectory = null,
            WriteToPane = Written.Add,
        };
    }

    private sealed record Harness(AgentChatPanel Panel, FakeRuntime Runtime, FakeContext Context, AgentConversationStoreService Store, Window Window);

    private Harness Create()
    {
        var runtime = new FakeRuntime();
        var context = new FakeContext();
        var store = new AgentConversationStoreService(Path.Combine(_dir, "agent"));
        var panel = new AgentChatPanel(runtime, store, context);
        var window = new Window { Width = 420, Height = 800, Content = panel };
        window.Show();
        panel.RefreshThreads();
        Dispatcher.UIThread.RunJobs();
        return new Harness(panel, runtime, context, store, window);
    }

    private static AgentRuntimeUpdate Update(AgentRuntimeUpdateType type, string threadId, string message = "") => new()
    {
        Type = type,
        WorkspaceId = "ws1",
        SurfaceId = "tab1",
        PaneId = "pane1",
        ThreadId = threadId,
        Message = message,
        CreatedAtUtc = DateTime.UtcNow,
    };

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void RuntimeUpdates_RenderUserAndStreamingAssistantMessages()
    {
        var h = Create();
        var thread = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");

        // Raised from a worker thread, as the runtime does.
        Task.Run(() =>
        {
            h.Runtime.Raise(Update(AgentRuntimeUpdateType.ThreadChanged, thread.Id));
            h.Runtime.Raise(Update(AgentRuntimeUpdateType.UserMessage, thread.Id, "fix the build"));
            h.Runtime.Raise(Update(AgentRuntimeUpdateType.AssistantDelta, thread.Id, "Looking"));
        }).Wait();
        Pump();

        h.Panel.SelectedThreadId.Should().Be(thread.Id);
        h.Panel.VisibleMessages.Select(m => m.Role).Should().Equal("user", "assistant");
        h.Panel.VisibleMessages[0].Content.Should().Be("fix the build");
        var streaming = h.Panel.VisibleMessages[1];
        streaming.Content.Should().Be("Looking");
        streaming.Meta.Should().Be("streaming...");
        h.Panel.StatusText.Should().Be("Streaming response...");
        var element = Element(h.Panel, streaming);

        h.Runtime.Raise(Update(AgentRuntimeUpdateType.AssistantDelta, thread.Id, " at the"));
        h.Runtime.Raise(Update(AgentRuntimeUpdateType.AssistantDelta, thread.Id, " log."));
        Pump();

        h.Panel.VisibleMessages.Should().HaveCount(2, "deltas extend the streaming message");
        Element(h.Panel, h.Panel.VisibleMessages[1]).Should().BeSameAs(element, "a delta updates the text, it doesn't rebuild the list");
        ContentText(element).Should().Be("Looking at the log.");

        h.Runtime.Raise(new AgentRuntimeUpdate
        {
            Type = AgentRuntimeUpdateType.AssistantCompleted,
            WorkspaceId = "ws1",
            SurfaceId = "tab1",
            PaneId = "pane1",
            ThreadId = thread.Id,
            Message = "Looking at the log. Done.",
            InputTokens = 10,
            OutputTokens = 5,
            TotalTokens = 15,
            EstimatedContextTokens = 900,
            ContextBudgetTokens = 24000,
            Provider = "openai",
            Model = "gpt-test",
        });
        Pump();

        h.Panel.VisibleMessages.Should().HaveCount(2);
        ContentText(Element(h.Panel, h.Panel.VisibleMessages[1])).Should().Be("Looking at the log. Done.");
        h.Panel.VisibleMessages[1].Meta.Should().Contain("total:15").And.Contain("openai/gpt-test");
        h.Panel.UsageText.Should().Be("Usage: in 10 · out 5 · total 15");
        h.Panel.ContextText.Should().Be("Context: 900/24000 tokens");
        h.Panel.StatusText.Should().Be("Response completed");
    }

    [AvaloniaFact]
    public void ErrorMessages_SayErrorInTheHeader_NotOnlyInColour()
    {
        var h = Create();
        var thread = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");
        h.Runtime.Raise(Update(AgentRuntimeUpdateType.ThreadChanged, thread.Id));
        h.Runtime.Raise(Update(AgentRuntimeUpdateType.Error, thread.Id, "401 Unauthorized"));
        Pump();

        var error = h.Panel.VisibleMessages.Single();
        error.Role.Should().Be("error");
        HeaderText(Element(h.Panel, error)).Should().StartWith("! error");
        h.Panel.StatusText.Should().Be("Error: 401 Unauthorized");
    }

    [AvaloniaFact]
    public void Updates_ForAnotherTab_AreIgnored()
    {
        var h = Create();
        var thread = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");
        h.Runtime.Raise(Update(AgentRuntimeUpdateType.ThreadChanged, thread.Id));
        Pump();

        var other = Update(AgentRuntimeUpdateType.UserMessage, thread.Id, "elsewhere");
        other.SurfaceId = "tab2";
        h.Runtime.Raise(other);
        Pump();

        h.Panel.VisibleMessages.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Filter_ShowsMatchingMessagesOnly_AndClearingShowsAll()
    {
        var h = Create();
        var thread = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");
        AddStored(h.Store, thread.Id, "user", "deploy alpha");
        AddStored(h.Store, thread.Id, "assistant", "alpha is deployed");
        AddStored(h.Store, thread.Id, "user", "now beta");
        h.Panel.RefreshThreads();
        Pump();
        h.Panel.VisibleMessages.Should().HaveCount(3);

        h.Panel.MessageFilterBox.Text = "BETA";
        Pump();
        h.Panel.VisibleMessages.Select(m => m.Content).Should().Equal("now beta");

        h.Panel.MessageFilterBox.Text = "";
        Pump();
        h.Panel.VisibleMessages.Should().HaveCount(3);
    }

    [AvaloniaFact]
    public void Enter_SendsThePrompt_ShiftEnter_DoesNot()
    {
        var h = Create();
        h.Panel.PromptBox.Text = "explain this error";

        PressEnter(h.Panel.PromptBox, KeyModifiers.Shift);
        h.Runtime.Sent.Should().BeEmpty("Shift+Enter is a new line");

        PressEnter(h.Panel.PromptBox, KeyModifiers.None);
        Pump();

        h.Runtime.Sent.Should().ContainSingle();
        var (prompt, context, threadId) = h.Runtime.Sent[0];
        prompt.Should().Be("explain this error");
        context.PaneId.Should().Be("pane1");
        context.SurfaceId.Should().Be("tab1");
        threadId.Should().NotBeNullOrEmpty("a thread is created for the first prompt");
        h.Store.GetThread(threadId!).Should().NotBeNull();
        h.Runtime.GetActiveThreadId("ws1", "tab1", "pane1").Should().Be(threadId);
        h.Panel.PromptBox.Text.Should().BeEmpty();
        h.Panel.StatusText.Should().Be("Prompt sent");
    }

    [AvaloniaFact]
    public void Send_Rejected_KeepsThePrompt()
    {
        var h = Create();
        h.Runtime.Accept = false;
        h.Panel.PromptBox.Text = "hello";

        h.Panel.SendPrompt();

        h.Panel.PromptBox.Text.Should().Be("hello");
        h.Panel.StatusText.Should().Be("Agent did not accept the prompt");
    }

    [AvaloniaFact]
    public void ThreadPicker_NewThread_BecomesThePanesActiveThread()
    {
        var h = Create();
        var first = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");
        AddStored(h.Store, first.Id, "user", "old question");
        h.Panel.RefreshThreads();
        Pump();
        h.Panel.SelectedThreadId.Should().Be(first.Id);

        h.Panel.CreateNewThread();
        Pump();

        h.Panel.SelectedThreadId.Should().NotBe(first.Id);
        h.Runtime.GetActiveThreadId("ws1", "tab1", "pane1").Should().Be(h.Panel.SelectedThreadId);
        h.Panel.VisibleMessages.Should().BeEmpty();
        h.Panel.ThreadList.ItemCount.Should().Be(2);

        h.Panel.ThreadList.SelectedItem = h.Panel.ThreadList.Items.OfType<AgentChatThreadItem>().Single(t => t.Id == first.Id);
        Pump();
        h.Panel.SelectedThreadId.Should().Be(first.Id);
        h.Runtime.GetActiveThreadId("ws1", "tab1", "pane1").Should().Be(first.Id);
        h.Panel.VisibleMessages.Select(m => m.Content).Should().Equal("old question");
    }

    [AvaloniaFact]
    public void ChatFont_ComesFromSettings_Clamped()
    {
        var h = Create();
        var settings = new ShepherdSettings { FontFamily = "Consolas" };
        settings.Agent.ChatFontFamily = "";
        settings.Agent.ChatFontSize = 40;

        h.Panel.ApplySettings(settings);

        h.Panel.ChatFont.Name.Should().Be("Consolas");
        h.Panel.ChatFontSize.Should().Be(28);
        h.Panel.PromptBox.FontSize.Should().Be(28);
    }

    [AvaloniaFact]
    public void CloseButton_RaisesCloseRequested()
    {
        var h = Create();
        bool closed = false;
        h.Panel.CloseRequested += () => closed = true;

        var close = h.Panel.GetLogicalDescendants().OfType<Button>()
            .Single(b => global::Avalonia.Automation.AutomationProperties.GetName(b) == "Hide Agent Chat");
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        closed.Should().BeTrue();
    }

    [AvaloniaFact]
    public void HiddenPanel_RefreshesThreadsWhenShown()
    {
        var h = Create();
        h.Panel.IsVisible = false;
        var thread = h.Store.CreateThread("ws1", "tab1", "pane1", "assistant");
        Pump();
        h.Panel.ThreadList.ItemCount.Should().Be(0, "no thread-list work while hidden");

        h.Panel.IsVisible = true;
        Pump();

        h.Panel.ThreadList.ItemCount.Should().Be(1);
        h.Panel.SelectedThreadId.Should().Be(thread.Id);
    }

    // ── Pane "/agent …" interception ─────────────────────────────

    [AvaloniaFact]
    public void TerminalView_InterceptedLine_SwallowsEnterAndCancelsTheLine()
    {
        var (view, writes, window) = TerminalHarness();
        var offered = new List<string>();
        view.CommandInterceptRequested += line =>
        {
            offered.Add(line);
            return line.StartsWith("/agent", StringComparison.Ordinal);
        };

        view.HandleTextInput("/agent hi");
        PressEnter(view, KeyModifiers.None);

        offered.Should().Equal("/agent hi");
        writes.ToString().Should().Be("/agent hi\u0003", "the Enter never reaches the shell; Ctrl+C cancels the echoed line");
        window.Close();
    }

    [AvaloniaFact]
    public void TerminalView_OtherLines_ReachTheShell()
    {
        var (view, writes, window) = TerminalHarness();
        view.CommandInterceptRequested += line => line.StartsWith("/agent", StringComparison.Ordinal);
        string? submitted = null;
        view.CommandSubmitted += line => submitted = line;

        view.HandleTextInput("ls");
        PressEnter(view, KeyModifiers.None);

        writes.ToString().Should().Be("ls\r");
        submitted.Should().Be("ls");
        window.Close();
    }

    // ── Settings → Agent chat ────────────────────────────────────

    [AvaloniaFact]
    public void Settings_AgentChat_LoadsAndSaves()
    {
        SettingsService.Reset();
        try
        {
            SettingsService.Current.Agent.ActiveProvider = "anthropic";
            SettingsService.Current.Agent.ChatFontSize = 15;
            var window = new SettingsWindow("Agent", Options());

            window.AgentProviderCombo.SelectedItem.Should().Be("anthropic");
            window.AgentChatFontSizeBox.Text.Should().Be("15");
            window.AgentHandlerBox.Text.Should().Be("/agent");

            window.AgentEnabledCheck.IsChecked = true;
            window.AgentHandlerBox.Text = "/ai";
            window.AgentChatOnStartupCheck.IsChecked = false;
            window.McpServerNameBox.Text = "files";
            window.McpServerCommandBox.Text = "npx";
            window.McpServerEnabledCheck.IsChecked = true;
            ClickButton(window, "Add / Update", window.McpServerNameBox);
            window.Save().Should().BeNull();

            var agent = SettingsService.Current.Agent;
            agent.Enabled.Should().BeTrue();
            agent.Handler.Should().Be("/ai");
            agent.McpServers.Should().ContainSingle(s => s.Name == "files" && s.Command == "npx" && s.Enabled);
            SettingsService.Current.AgentChatVisibleOnStartup.Should().BeFalse();
        }
        finally
        {
            SettingsService.Reset();
        }
    }

    [AvaloniaFact]
    public void Settings_InvalidMcpJson_SavesNothing()
    {
        SettingsService.Reset();
        try
        {
            var before = SettingsService.Current.Agent.Handler;
            var window = new SettingsWindow("Appearance", Options());
            window.AgentHandlerBox.Text = "/changed";
            window.McpServersModeCombo.SelectedIndex = 1;
            window.McpServersJsonBox.Text = "{ not an array";

            var error = window.Save();

            error.Should().Contain("MCP servers JSON");
            SettingsService.Current.Agent.Handler.Should().Be(before);
            window.CurrentSection.Should().Be("Agent");
        }
        finally
        {
            SettingsService.Reset();
        }
    }

    // ── Helpers ──────────────────────────────────────────────────

    private SettingsWindowOptions Options() => new()
    {
        ClaudeSettingsPath = Path.Combine(_dir, "claude", "settings.json"),
        CodexConfigPath = Path.Combine(_dir, "codex", "config.toml"),
        LocateStermExe = () => null,
        Fonts = () => ["Consolas"],
        Presets = new Core.Services.Layouts.LayoutPresetStore(Path.Combine(_dir, "layouts")),
        UpdatesSupported = false,
    };

    private static void AddStored(AgentConversationStoreService store, string threadId, string role, string content) =>
        store.AppendMessage(new AgentConversationMessage
        {
            ThreadId = threadId,
            Role = role,
            Content = content,
            CreatedAtUtc = DateTime.UtcNow,
        });

    private static Border Element(AgentChatPanel panel, AgentChatMessage message) =>
        panel.GetLogicalDescendants().OfType<Border>().Single(b => ReferenceEquals(b.Tag, message));

    private static string ContentText(Border element) =>
        element.GetLogicalDescendants().OfType<SelectableTextBlock>().Single().Text ?? "";

    private static string HeaderText(Border element) =>
        element.GetLogicalDescendants().OfType<TextBlock>().First(t => t is not SelectableTextBlock).Text ?? "";

    private static void PressEnter(InputElement target, KeyModifiers modifiers) =>
        target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = modifiers, Source = target });

    private static void ClickButton(SettingsWindow window, string label, Control near)
    {
        var section = near.GetLogicalAncestors().OfType<Border>().First();
        var button = section.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static (TerminalView View, StringBuilder Writes, Window Window) TerminalHarness()
    {
        var writes = new StringBuilder();
        var view = new TerminalView();
        var window = new Window { Width = 600, Height = 200, Content = view };
        window.Show();
        var session = new TerminalSession("chat-test", 80, 10)
        {
            DaemonWrite = bytes =>
            {
                writes.Append(Encoding.UTF8.GetString(bytes));
                return Task.CompletedTask;
            },
            DaemonResize = (_, _) => Task.CompletedTask,
        };
        view.AttachSession(session);
        window.Closed += (_, _) => session.Dispose();
        return (view, writes, window);
    }
}
