using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Services.Agent;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// Settings → Agent: the agent chat cards (port of the WPF Agent section): handler, provider and
/// models, API keys, tools, pane submit, agent files, chat panel font, conversation memory, custom
/// tools and MCP servers (creator list or JSON). API keys live in <see cref="SecretStoreService"/>:
/// the boxes show a mask when a key is stored and only a newly typed key is written (Clear removes
/// it). The JSON lists are parsed and validated before anything is saved.
/// </summary>
public sealed partial class SettingsWindow
{
    private const string SecretMask = "********";
    private static readonly string[] Providers = ["openai", "anthropic"];
    private static readonly string[] SubmitKeys = ["auto", "enter", "linefeed", "crlf"];
    private static readonly string[] ListModes = ["Creator", "JSON"];
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal readonly CheckBox AgentEnabledCheck = SettingsKit.Check("Enable pane handler commands");
    internal readonly CheckBox AgentChatOnStartupCheck = SettingsKit.Check("Show the agent chat panel when Shepherd Term starts");
    internal readonly TextBox AgentNameBox = SettingsKit.Text(width: 220);
    internal readonly TextBox AgentHandlerBox = SettingsKit.Text(width: 220);
    internal readonly TextBox AgentAdditionalHandlersBox = SettingsKit.Text(width: 320);
    internal readonly ComboBox AgentProviderCombo = new() { Width = 160, ItemsSource = Providers };
    internal readonly TextBox AgentSystemPromptBox = MultiLine(70);

    internal readonly TextBox OpenAiBaseUrlBox = SettingsKit.Text();
    internal readonly TextBox OpenAiModelBox = SettingsKit.Text(width: 260);
    internal readonly TextBox OpenAiApiKeyBox = SecretBox();
    internal readonly TextBox AnthropicBaseUrlBox = SettingsKit.Text();
    internal readonly TextBox AnthropicModelBox = SettingsKit.Text(width: 260);
    internal readonly TextBox AnthropicApiKeyBox = SecretBox();

    internal readonly CheckBox AgentBashToolCheck = SettingsKit.Check("Let the agent run shell commands (bash_run)");
    internal readonly TextBox AgentBashTimeoutBox = SettingsKit.Text(width: 80);
    internal readonly CheckBox AgentWebSearchCheck = SettingsKit.Check("Web search through Exa (web_search)");
    internal readonly TextBox ExaBaseUrlBox = SettingsKit.Text();
    internal readonly TextBox ExaApiKeyBox = SecretBox();

    internal readonly ComboBox AgentDefaultSubmitKeyCombo = new() { Width = 140, ItemsSource = SubmitKeys };
    internal readonly CheckBox AgentEnableSubmitFallbackCheck = SettingsKit.Check("Try the next key when the first didn't submit");
    internal readonly TextBox AgentSubmitFallbackWaitMsBox = SettingsKit.Text(width: 80);
    internal readonly TextBox AgentSubmitFallbackOrderBox = SettingsKit.Text(width: 220);
    internal readonly CheckBox AgentEnableSubmitProfilesCheck = SettingsKit.Check("Use per-target submit profiles");
    internal readonly TextBox AgentSubmitProfilesJsonBox = MultiLine(90, mono: true);

    internal readonly CheckBox AgentAutoDiscoverFilesCheck = SettingsKit.Check("Find AGENTS.md and skills/ from the pane's folder");
    internal readonly TextBox AgentInstructionsPathBox = SettingsKit.Text();
    internal readonly TextBox AgentSkillsRootPathBox = SettingsKit.Text();

    internal readonly AutoCompleteBox AgentChatFontFamilyBox = new() { Width = 320, HorizontalAlignment = HorizontalAlignment.Left, FilterMode = AutoCompleteFilterMode.ContainsOrdinal, MinimumPrefixLength = 0 };
    internal readonly TextBox AgentChatFontSizeBox = SettingsKit.Text(width: 80);

    internal readonly CheckBox AgentMemoryCheck = SettingsKit.Check("Remember the thread's earlier messages");
    internal readonly CheckBox AgentStreamingCheck = SettingsKit.Check("Stream responses");
    internal readonly CheckBox AgentAutoCompactCheck = SettingsKit.Check("Summarize old messages near the context budget");
    internal readonly TextBox AgentContextMaxMessagesBox = SettingsKit.Text(width: 100);
    internal readonly TextBox AgentContextBudgetTokensBox = SettingsKit.Text(width: 100);
    internal readonly TextBox AgentCompactThresholdBox = SettingsKit.Text(width: 100);
    internal readonly TextBox AgentKeepRecentOnCompactionBox = SettingsKit.Text(width: 100);

    internal readonly ComboBox CustomToolsModeCombo = new() { Width = 140, ItemsSource = ListModes };
    internal readonly ListBox CustomToolsList = new() { Height = 90 };
    internal readonly TextBox CustomToolNameBox = SettingsKit.Text(width: 260);
    internal readonly TextBox CustomToolDescriptionBox = SettingsKit.Text();
    internal readonly TextBox CustomToolCommandTemplateBox = SettingsKit.Text();
    internal readonly CheckBox CustomToolEnabledCheck = SettingsKit.Check("Enabled");
    internal readonly TextBox CustomToolsJsonBox = MultiLine(110, mono: true);
    private readonly StackPanel _customToolsCreator = new();

    internal readonly ComboBox McpServersModeCombo = new() { Width = 140, ItemsSource = ListModes };
    internal readonly ListBox McpServersList = new() { Height = 90 };
    internal readonly TextBox McpServerNameBox = SettingsKit.Text(width: 260);
    internal readonly TextBox McpServerCommandBox = SettingsKit.Text();
    internal readonly TextBox McpServerArgumentsBox = SettingsKit.Text();
    internal readonly TextBox McpServerWorkingDirectoryBox = SettingsKit.Text();
    internal readonly CheckBox McpServerEnabledCheck = SettingsKit.Check("Enabled");
    internal readonly TextBox McpServersJsonBox = MultiLine(110, mono: true);
    private readonly StackPanel _mcpServersCreator = new();

    private readonly List<AgentCustomToolConfig> _customToolsDraft = [];
    private readonly List<AgentMcpServerConfig> _mcpServersDraft = [];
    private bool _clearOpenAiKey;
    private bool _clearAnthropicKey;
    private bool _clearExaKey;

    private sealed record AgentChatDraft(List<AgentSubmitProfileConfig> SubmitProfiles, List<AgentCustomToolConfig> CustomTools, List<AgentMcpServerConfig> McpServers);

    private static TextBox MultiLine(double minHeight, bool mono = false)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = mono ? TextWrapping.NoWrap : TextWrapping.Wrap,
            MinHeight = minHeight,
            MaxHeight = 220,
            FontSize = 12,
        };
        if (mono)
            box.FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        return box;
    }

    private static TextBox SecretBox() => new() { PasswordChar = '•', MinHeight = 28, Padding = new Thickness(6, 4), Width = 320, HorizontalAlignment = HorizontalAlignment.Left };

    private Control SecretRow(TextBox box, Action clear)
    {
        var button = SettingsKit.Button("Clear");
        button.Margin = new Thickness(8, 0, 0, 0);
        button.Click += (_, _) =>
        {
            box.Text = "";
            clear();
        };
        return SettingsKit.Horizontal(box, button);
    }

    /// <summary>Adds the agent chat cards to the Agent section (after the dashboard / quick keys cards).</summary>
    private void BuildAgentChatSection()
    {
        var s = _sections["Agent"];
        ToolTip.SetTip(AgentAdditionalHandlersBox, "Comma/space separated aliases (e.g. /bot /assistant).");
        s.Children.Add(SettingsKit.Card("Agent chat",
            $"An OpenAI- or Anthropic-compatible agent with Shepherd Term tools. Chat in the side panel ({Terminal.Shortcuts.Label("A", shift: true)} or " +
            "\"Toggle Agent Chat\"), or type the handler in a pane (/agent fix the build): the reply is typed back as shell comments.",
            SettingsKit.Row("Enable Agent", AgentEnabledCheck),
            SettingsKit.Row("Chat panel", AgentChatOnStartupCheck),
            SettingsKit.Row("Agent Name", AgentNameBox),
            SettingsKit.Row("Primary Handler", AgentHandlerBox),
            SettingsKit.Row("Extra Handlers", AgentAdditionalHandlersBox),
            SettingsKit.Row("Active Provider", AgentProviderCombo),
            SettingsKit.Row("System Prompt", AgentSystemPromptBox, bottom: 0)));

        s.Children.Add(SettingsKit.Card("OpenAI-Compatible", null,
            SettingsKit.Row("Base URL", OpenAiBaseUrlBox),
            SettingsKit.Row("Model", OpenAiModelBox),
            SettingsKit.Row("API Key", SecretRow(OpenAiApiKeyBox, () => _clearOpenAiKey = true), bottom: 0)));
        s.Children.Add(SettingsKit.Card("Anthropic-Compatible", null,
            SettingsKit.Row("Base URL", AnthropicBaseUrlBox),
            SettingsKit.Row("Model", AnthropicModelBox),
            SettingsKit.Row("API Key", SecretRow(AnthropicApiKeyBox, () => _clearAnthropicKey = true), bottom: 0)));
        AutomationName(OpenAiApiKeyBox, "OpenAI API Key");
        AutomationName(AnthropicApiKeyBox, "Anthropic API Key");
        AutomationName(ExaApiKeyBox, "Exa API Key");

        s.Children.Add(SettingsKit.Card("Tools", null,
            SettingsKit.Row("Bash Tool", AgentBashToolCheck),
            SettingsKit.Row("Bash Timeout (sec)", AgentBashTimeoutBox),
            SettingsKit.Row("Web Search", AgentWebSearchCheck),
            SettingsKit.Row("Exa Base URL", ExaBaseUrlBox),
            SettingsKit.Row("Exa API Key", SecretRow(ExaApiKeyBox, () => _clearExaKey = true), bottom: 0)));

        ToolTip.SetTip(AgentSubmitFallbackOrderBox, "Comma-separated keys, e.g. enter,linefeed,crlf");
        ToolTip.SetTip(AgentSubmitProfilesJsonBox, "submitOrder keys: enter,linefeed,crlf. Patterns support substring or wildcard * and ?.");
        var profilesHint = SettingsKit.Hint("Submit Profiles JSON (array). Fields: enabled, name, workspacePattern, surfacePattern, panePattern, commandPattern, tailPattern, submitOrder, repeatCount, delayMs, waitMs, autoOnly.", 11.5);
        s.Children.Add(SettingsKit.Card("Pane Submit", "How the agent presses Enter after typing into a pane (sterm_pane_run).",
            SettingsKit.Row("Default Submit Key", AgentDefaultSubmitKeyCombo),
            SettingsKit.Row("Auto Fallback", AgentEnableSubmitFallbackCheck),
            SettingsKit.Row("Fallback Wait (ms)", AgentSubmitFallbackWaitMsBox),
            SettingsKit.Row("Fallback Order", AgentSubmitFallbackOrderBox),
            SettingsKit.Row("Submit Profiles", AgentEnableSubmitProfilesCheck),
            Indented(profilesHint),
            SettingsKit.Row("Profiles JSON", AgentSubmitProfilesJsonBox, bottom: 0)));

        ToolTip.SetTip(AgentInstructionsPathBox, "Path to agents.md/AGENTS.md file. Leave empty to use auto discovery.");
        ToolTip.SetTip(AgentSkillsRootPathBox, "Path to skills root folder. Leave empty to use auto discovery.");
        s.Children.Add(SettingsKit.Card("Agent Files & Skills", null,
            SettingsKit.Row("Auto Discover", AgentAutoDiscoverFilesCheck),
            SettingsKit.Row("Instructions Path", AgentInstructionsPathBox),
            SettingsKit.Row("Skills Root Path", AgentSkillsRootPathBox, bottom: 0)));

        AgentChatFontFamilyBox.ItemsSource = InstalledFonts();
        s.Children.Add(SettingsKit.Card("Chat Panel", null,
            SettingsKit.Row("Chat Font Family", AgentChatFontFamilyBox),
            SettingsKit.Row("Chat Font Size", AgentChatFontSizeBox, bottom: 0)));

        s.Children.Add(SettingsKit.Card("Conversation Memory", null,
            SettingsKit.Row("Memory", AgentMemoryCheck),
            SettingsKit.Row("Streaming", AgentStreamingCheck),
            SettingsKit.Row("Auto Compact", AgentAutoCompactCheck),
            SettingsKit.Row("Max Context Messages", AgentContextMaxMessagesBox),
            SettingsKit.Row("Context Budget Tokens", AgentContextBudgetTokensBox),
            SettingsKit.Row("Compact Threshold %", AgentCompactThresholdBox),
            SettingsKit.Row("Keep Recent on Compact", AgentKeepRecentOnCompactionBox, bottom: 0)));

        s.Children.Add(BuildCustomToolsCard());
        s.Children.Add(BuildMcpServersCard());
    }

    private static void AutomationName(Control control, string name) =>
        global::Avalonia.Automation.AutomationProperties.SetName(control, name);

    private Border BuildCustomToolsCard()
    {
        SettingsKit.Compact(CustomToolsList, vertical: 2);
        CustomToolsList.ItemTemplate = new FuncDataTemplate<AgentCustomToolConfig>((tool, _) =>
            new TextBlock { Text = tool == null ? "" : $"{(tool.Enabled ? "✓" : "○")} {tool.Name}", FontSize = 12 }, supportsRecycling: false);
        CustomToolsList.SelectionChanged += (_, _) =>
        {
            if (CustomToolsList.SelectedItem is not AgentCustomToolConfig tool)
                return;
            CustomToolNameBox.Text = tool.Name;
            CustomToolDescriptionBox.Text = tool.Description;
            CustomToolCommandTemplateBox.Text = tool.CommandTemplate;
            CustomToolEnabledCheck.IsChecked = tool.Enabled;
        };
        var add = SettingsKit.Button("Add / Update");
        add.Click += async (_, _) =>
        {
            if (AddOrUpdateCustomTool() is { } error)
                await SettingsKit.ShowMessageAsync(this, "Settings", error);
        };
        var remove = SettingsKit.Button("Remove Selected");
        remove.Click += (_, _) =>
        {
            if (CustomToolsList.SelectedItem is AgentCustomToolConfig selected)
            {
                _customToolsDraft.Remove(selected);
                RefreshCustomTools();
            }
        };
        _customToolsCreator.Children.Add(SettingsKit.Row("Tools", CustomToolsList));
        _customToolsCreator.Children.Add(SettingsKit.Row("Name", CustomToolNameBox));
        _customToolsCreator.Children.Add(SettingsKit.Row("Description", CustomToolDescriptionBox));
        _customToolsCreator.Children.Add(SettingsKit.Row("Command Template", CustomToolCommandTemplateBox));
        _customToolsCreator.Children.Add(SettingsKit.Row("", CustomToolEnabledCheck));
        _customToolsCreator.Children.Add(SettingsKit.Row("", SettingsKit.Horizontal(add, remove), bottom: 0));
        var json = new StackPanel
        {
            Children =
            {
                Indented(SettingsKit.Hint("Custom Tools JSON (array of { enabled, name, description, commandTemplate })", 11.5)),
                SettingsKit.Row("JSON", CustomToolsJsonBox, bottom: 0),
            },
        };
        CustomToolsModeCombo.SelectionChanged += (_, _) => UpdateListModes();
        _customToolsJsonPanel = json;
        return SettingsKit.Card("Custom Tools", "Shell command templates the agent can call ({{argument}} placeholders, run in the pane's folder).",
            SettingsKit.Row("Mode", CustomToolsModeCombo), _customToolsCreator, json);
    }

    private Border BuildMcpServersCard()
    {
        SettingsKit.Compact(McpServersList, vertical: 2);
        McpServersList.ItemTemplate = new FuncDataTemplate<AgentMcpServerConfig>((server, _) =>
            new TextBlock { Text = server == null ? "" : $"{(server.Enabled ? "✓" : "○")} {server.Name}", FontSize = 12 }, supportsRecycling: false);
        McpServersList.SelectionChanged += (_, _) =>
        {
            if (McpServersList.SelectedItem is not AgentMcpServerConfig server)
                return;
            McpServerNameBox.Text = server.Name;
            McpServerCommandBox.Text = server.Command;
            McpServerArgumentsBox.Text = server.Arguments;
            McpServerWorkingDirectoryBox.Text = server.WorkingDirectory;
            McpServerEnabledCheck.IsChecked = server.Enabled;
        };
        var add = SettingsKit.Button("Add / Update");
        add.Click += async (_, _) =>
        {
            if (AddOrUpdateMcpServer() is { } error)
                await SettingsKit.ShowMessageAsync(this, "Settings", error);
        };
        var remove = SettingsKit.Button("Remove Selected");
        remove.Click += (_, _) =>
        {
            if (McpServersList.SelectedItem is AgentMcpServerConfig selected)
            {
                _mcpServersDraft.Remove(selected);
                RefreshMcpServers();
            }
        };
        _mcpServersCreator.Children.Add(SettingsKit.Row("Servers", McpServersList));
        _mcpServersCreator.Children.Add(SettingsKit.Row("Name", McpServerNameBox));
        _mcpServersCreator.Children.Add(SettingsKit.Row("Command", McpServerCommandBox));
        _mcpServersCreator.Children.Add(SettingsKit.Row("Arguments", McpServerArgumentsBox));
        _mcpServersCreator.Children.Add(SettingsKit.Row("Working Dir", McpServerWorkingDirectoryBox));
        _mcpServersCreator.Children.Add(SettingsKit.Row("", McpServerEnabledCheck));
        _mcpServersCreator.Children.Add(SettingsKit.Row("", SettingsKit.Horizontal(add, remove), bottom: 0));
        var json = new StackPanel
        {
            Children =
            {
                Indented(SettingsKit.Hint("MCP Servers JSON (array of { enabled, name, command, arguments, workingDirectory })", 11.5)),
                SettingsKit.Row("JSON", McpServersJsonBox, bottom: 0),
            },
        };
        McpServersModeCombo.SelectionChanged += (_, _) => UpdateListModes();
        _mcpServersJsonPanel = json;
        return SettingsKit.Card("MCP Servers", "Model Context Protocol servers started over stdio; their tools are offered to the agent.",
            SettingsKit.Row("Mode", McpServersModeCombo), _mcpServersCreator, json);
    }

    private StackPanel? _customToolsJsonPanel;
    private StackPanel? _mcpServersJsonPanel;

    private void UpdateListModes()
    {
        bool toolsJson = CustomToolsModeCombo.SelectedIndex == 1;
        _customToolsCreator.IsVisible = !toolsJson;
        if (_customToolsJsonPanel != null) _customToolsJsonPanel.IsVisible = toolsJson;
        bool serversJson = McpServersModeCombo.SelectedIndex == 1;
        _mcpServersCreator.IsVisible = !serversJson;
        if (_mcpServersJsonPanel != null) _mcpServersJsonPanel.IsVisible = serversJson;
    }

    private string? AddOrUpdateCustomTool()
    {
        var draft = new AgentCustomToolConfig
        {
            Enabled = CustomToolEnabledCheck.IsChecked == true,
            Name = (CustomToolNameBox.Text ?? "").Trim(),
            Description = (CustomToolDescriptionBox.Text ?? "").Trim(),
            CommandTemplate = (CustomToolCommandTemplateBox.Text ?? "").Trim(),
        };
        if (draft.Name.Length == 0)
            return "Custom tool name is required.";
        if (draft.CommandTemplate.Length == 0)
            return "Custom tool command template is required.";
        int idx = _customToolsDraft.FindIndex(t => string.Equals(t.Name, draft.Name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _customToolsDraft[idx] = draft;
        else _customToolsDraft.Add(draft);
        RefreshCustomTools();
        return null;
    }

    private string? AddOrUpdateMcpServer()
    {
        var draft = new AgentMcpServerConfig
        {
            Enabled = McpServerEnabledCheck.IsChecked == true,
            Name = (McpServerNameBox.Text ?? "").Trim(),
            Command = (McpServerCommandBox.Text ?? "").Trim(),
            Arguments = (McpServerArgumentsBox.Text ?? "").Trim(),
            WorkingDirectory = (McpServerWorkingDirectoryBox.Text ?? "").Trim(),
        };
        if (draft.Name.Length == 0)
            return "MCP server name is required.";
        if (draft.Command.Length == 0)
            return "MCP server command is required.";
        int idx = _mcpServersDraft.FindIndex(s => string.Equals(s.Name, draft.Name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _mcpServersDraft[idx] = draft;
        else _mcpServersDraft.Add(draft);
        RefreshMcpServers();
        return null;
    }

    private void RefreshCustomTools()
    {
        CustomToolsList.ItemsSource = null;
        CustomToolsList.ItemsSource = _customToolsDraft.ToList();
        CustomToolsJsonBox.Text = JsonSerializer.Serialize(_customToolsDraft, IndentedJson);
    }

    private void RefreshMcpServers()
    {
        McpServersList.ItemsSource = null;
        McpServersList.ItemsSource = _mcpServersDraft.ToList();
        McpServersJsonBox.Text = JsonSerializer.Serialize(_mcpServersDraft, IndentedJson);
    }

    private void LoadAgentChatSettings(ShepherdSettings s)
    {
        var agent = s.Agent ?? new AgentSettings();
        AgentEnabledCheck.IsChecked = agent.Enabled;
        AgentChatOnStartupCheck.IsChecked = s.AgentChatVisibleOnStartup;
        AgentNameBox.Text = string.IsNullOrWhiteSpace(agent.AgentName) ? "assistant" : agent.AgentName;
        AgentHandlerBox.Text = string.IsNullOrWhiteSpace(agent.Handler) ? "/agent" : agent.Handler;
        AgentAdditionalHandlersBox.Text = agent.AdditionalHandlers ?? "";
        AgentSystemPromptBox.Text = string.IsNullOrWhiteSpace(agent.SystemPrompt)
            ? "You are a pragmatic engineering assistant running inside Shepherd Term. Keep responses concise and action-oriented."
            : agent.SystemPrompt;
        AgentProviderCombo.SelectedIndex = string.Equals(agent.ActiveProvider, "anthropic", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        OpenAiBaseUrlBox.Text = string.IsNullOrWhiteSpace(agent.OpenAi.BaseUrl) ? "https://api.openai.com/v1" : agent.OpenAi.BaseUrl;
        OpenAiModelBox.Text = string.IsNullOrWhiteSpace(agent.OpenAi.Model) ? "gpt-4o-mini" : agent.OpenAi.Model;
        OpenAiApiKeyBox.Text = MaskFor(agent.OpenAi.ApiKeySecretName);
        AnthropicBaseUrlBox.Text = string.IsNullOrWhiteSpace(agent.Anthropic.BaseUrl) ? "https://api.anthropic.com" : agent.Anthropic.BaseUrl;
        AnthropicModelBox.Text = string.IsNullOrWhiteSpace(agent.Anthropic.Model) ? "claude-3-5-sonnet-latest" : agent.Anthropic.Model;
        AnthropicApiKeyBox.Text = MaskFor(agent.Anthropic.ApiKeySecretName);

        AgentBashToolCheck.IsChecked = agent.EnableBashTool;
        AgentBashTimeoutBox.Text = Math.Clamp(agent.BashTimeoutSeconds, 1, 1800).ToString();
        AgentWebSearchCheck.IsChecked = agent.EnableWebSearchTool;
        ExaBaseUrlBox.Text = string.IsNullOrWhiteSpace(agent.Exa.BaseUrl) ? "https://api.exa.ai" : agent.Exa.BaseUrl;
        ExaApiKeyBox.Text = MaskFor(agent.Exa.ApiKeySecretName);

        var submitKey = (agent.DefaultSubmitKey ?? "auto").Trim().ToLowerInvariant();
        AgentDefaultSubmitKeyCombo.SelectedIndex = Math.Max(0, Array.IndexOf(SubmitKeys, submitKey));
        AgentEnableSubmitFallbackCheck.IsChecked = agent.EnableSubmitFallback;
        AgentSubmitFallbackWaitMsBox.Text = Math.Clamp(agent.SubmitFallbackWaitMs, 0, 5000).ToString();
        AgentSubmitFallbackOrderBox.Text = string.IsNullOrWhiteSpace(agent.SubmitFallbackOrder) ? "enter,linefeed" : agent.SubmitFallbackOrder;
        AgentEnableSubmitProfilesCheck.IsChecked = agent.EnableTargetSubmitProfiles;
        AgentSubmitProfilesJsonBox.Text = JsonSerializer.Serialize(agent.SubmitProfiles ?? [], IndentedJson);
        AgentAutoDiscoverFilesCheck.IsChecked = agent.AutoDiscoverAgentFiles;
        AgentInstructionsPathBox.Text = agent.AgentInstructionsPath ?? "";
        AgentSkillsRootPathBox.Text = agent.SkillsRootPath ?? "";
        AgentMemoryCheck.IsChecked = agent.EnableConversationMemory;
        AgentStreamingCheck.IsChecked = agent.EnableStreaming;
        AgentChatFontFamilyBox.Text = string.IsNullOrWhiteSpace(agent.ChatFontFamily) ? s.FontFamily : agent.ChatFontFamily;
        AgentChatFontSizeBox.Text = Math.Clamp(agent.ChatFontSize, 9, 28).ToString();
        AgentAutoCompactCheck.IsChecked = agent.AutoCompactContext;
        AgentContextMaxMessagesBox.Text = Math.Clamp(agent.MaxContextMessages, 8, 500).ToString();
        AgentContextBudgetTokensBox.Text = Math.Clamp(agent.ContextBudgetTokens, 2048, 1_000_000).ToString();
        AgentCompactThresholdBox.Text = Math.Clamp(agent.CompactThresholdPercent, 50, 95).ToString();
        AgentKeepRecentOnCompactionBox.Text = Math.Clamp(agent.KeepRecentMessagesOnCompaction, 4, 400).ToString();

        _customToolsDraft.Clear();
        _customToolsDraft.AddRange(agent.CustomTools ?? []);
        _mcpServersDraft.Clear();
        _mcpServersDraft.AddRange(agent.McpServers ?? []);
        RefreshCustomTools();
        RefreshMcpServers();
        CustomToolsModeCombo.SelectedIndex = agent.UseJsonForCustomTools ? 1 : 0;
        McpServersModeCombo.SelectedIndex = agent.UseJsonForMcpServers ? 1 : 0;
        UpdateListModes();

        _clearOpenAiKey = false;
        _clearAnthropicKey = false;
        _clearExaKey = false;
    }

    private static string MaskFor(string secretName) =>
        string.IsNullOrWhiteSpace(SecretStoreService.GetSecret(secretName)) ? "" : SecretMask;

    /// <summary>Parses and validates the JSON lists (nothing is written); the error names the problem.</summary>
    private bool TryReadAgentChatSettings(out AgentChatDraft draft, out string error)
    {
        draft = new AgentChatDraft([], [], []);
        if (!AgentSettingsJson.TryParseSubmitProfilesJson(AgentSubmitProfilesJsonBox.Text ?? "", out var profiles, out error)
            || !AgentSettingsJson.ValidateSubmitProfiles(profiles, out error))
            return false;

        List<AgentCustomToolConfig> tools;
        if (CustomToolsModeCombo.SelectedIndex == 1)
        {
            if (!AgentSettingsJson.TryParseCustomToolsJson(CustomToolsJsonBox.Text ?? "", out tools, out error))
                return false;
        }
        else
        {
            tools = _customToolsDraft.Select(CloneCustomTool).ToList();
        }
        if (!AgentSettingsJson.ValidateCustomTools(tools, out error))
            return false;

        List<AgentMcpServerConfig> servers;
        if (McpServersModeCombo.SelectedIndex == 1)
        {
            if (!AgentSettingsJson.TryParseMcpServersJson(McpServersJsonBox.Text ?? "", out servers, out error))
                return false;
        }
        else
        {
            servers = _mcpServersDraft.Select(CloneMcpServer).ToList();
        }
        if (!AgentSettingsJson.ValidateMcpServers(servers, out error))
            return false;

        draft = new AgentChatDraft(profiles, tools, servers);
        error = "";
        return true;
    }

    private void SaveAgentChatSettings(ShepherdSettings s, AgentChatDraft draft)
    {
        var agent = s.Agent ?? new AgentSettings();
        s.AgentChatVisibleOnStartup = AgentChatOnStartupCheck.IsChecked == true;
        agent.Enabled = AgentEnabledCheck.IsChecked == true;
        agent.AgentName = string.IsNullOrWhiteSpace(AgentNameBox.Text) ? "assistant" : AgentNameBox.Text.Trim();
        agent.Handler = string.IsNullOrWhiteSpace(AgentHandlerBox.Text) ? "/agent" : AgentHandlerBox.Text.Trim();
        agent.AdditionalHandlers = AgentAdditionalHandlersBox.Text?.Trim() ?? "";
        agent.SystemPrompt = AgentSystemPromptBox.Text?.Trim() ?? "";
        agent.ActiveProvider = AgentProviderCombo.SelectedItem as string ?? "openai";

        agent.OpenAi ??= new OpenAiCompatibleAgentSettings();
        agent.OpenAi.BaseUrl = OpenAiBaseUrlBox.Text?.Trim() ?? "";
        agent.OpenAi.Model = OpenAiModelBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(agent.OpenAi.ApiKeySecretName))
            agent.OpenAi.ApiKeySecretName = "agent.openai.apiKey";
        agent.Anthropic ??= new AnthropicAgentSettings();
        agent.Anthropic.BaseUrl = AnthropicBaseUrlBox.Text?.Trim() ?? "";
        agent.Anthropic.Model = AnthropicModelBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(agent.Anthropic.ApiKeySecretName))
            agent.Anthropic.ApiKeySecretName = "agent.anthropic.apiKey";
        agent.Exa ??= new ExaSearchSettings();
        agent.Exa.BaseUrl = ExaBaseUrlBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(agent.Exa.ApiKeySecretName))
            agent.Exa.ApiKeySecretName = "agent.exa.apiKey";

        agent.EnableBashTool = AgentBashToolCheck.IsChecked == true;
        if (int.TryParse(AgentBashTimeoutBox.Text, out var bashTimeout))
            agent.BashTimeoutSeconds = Math.Clamp(bashTimeout, 1, 1800);
        agent.EnableWebSearchTool = AgentWebSearchCheck.IsChecked == true;
        agent.DefaultSubmitKey = AgentDefaultSubmitKeyCombo.SelectedItem as string ?? "auto";
        agent.EnableSubmitFallback = AgentEnableSubmitFallbackCheck.IsChecked == true;
        if (int.TryParse(AgentSubmitFallbackWaitMsBox.Text, out var waitMs))
            agent.SubmitFallbackWaitMs = Math.Clamp(waitMs, 0, 5000);
        agent.SubmitFallbackOrder = AgentSubmitFallbackOrderBox.Text?.Trim() ?? "enter,linefeed";
        agent.EnableTargetSubmitProfiles = AgentEnableSubmitProfilesCheck.IsChecked == true;
        agent.SubmitProfiles = draft.SubmitProfiles;
        agent.AutoDiscoverAgentFiles = AgentAutoDiscoverFilesCheck.IsChecked == true;
        agent.AgentInstructionsPath = AgentInstructionsPathBox.Text?.Trim() ?? "";
        agent.SkillsRootPath = AgentSkillsRootPathBox.Text?.Trim() ?? "";
        agent.EnableConversationMemory = AgentMemoryCheck.IsChecked == true;
        agent.EnableStreaming = AgentStreamingCheck.IsChecked == true;
        agent.ChatFontFamily = (AgentChatFontFamilyBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(agent.ChatFontFamily))
            agent.ChatFontFamily = s.FontFamily;
        if (int.TryParse(AgentChatFontSizeBox.Text, out var chatFontSize))
            agent.ChatFontSize = Math.Clamp(chatFontSize, 9, 28);
        agent.AutoCompactContext = AgentAutoCompactCheck.IsChecked == true;
        if (int.TryParse(AgentContextMaxMessagesBox.Text, out var maxMessages))
            agent.MaxContextMessages = Math.Clamp(maxMessages, 8, 500);
        if (int.TryParse(AgentContextBudgetTokensBox.Text, out var budget))
            agent.ContextBudgetTokens = Math.Clamp(budget, 2048, 1_000_000);
        if (int.TryParse(AgentCompactThresholdBox.Text, out var threshold))
            agent.CompactThresholdPercent = Math.Clamp(threshold, 50, 95);
        if (int.TryParse(AgentKeepRecentOnCompactionBox.Text, out var keepRecent))
            agent.KeepRecentMessagesOnCompaction = Math.Clamp(keepRecent, 4, 400);
        agent.UseJsonForCustomTools = CustomToolsModeCombo.SelectedIndex == 1;
        agent.UseJsonForMcpServers = McpServersModeCombo.SelectedIndex == 1;
        agent.CustomTools = draft.CustomTools;
        agent.McpServers = draft.McpServers;
        _customToolsDraft.Clear();
        _customToolsDraft.AddRange(draft.CustomTools.Select(CloneCustomTool));
        _mcpServersDraft.Clear();
        _mcpServersDraft.AddRange(draft.McpServers.Select(CloneMcpServer));
        RefreshCustomTools();
        RefreshMcpServers();

        ApplySecretUpdate(OpenAiApiKeyBox, agent.OpenAi.ApiKeySecretName, ref _clearOpenAiKey);
        ApplySecretUpdate(AnthropicApiKeyBox, agent.Anthropic.ApiKeySecretName, ref _clearAnthropicKey);
        ApplySecretUpdate(ExaApiKeyBox, agent.Exa.ApiKeySecretName, ref _clearExaKey);
        s.Agent = agent;
    }

    /// <summary>Same rules as WPF: Clear removes the key, the mask or an empty box keeps it, anything else is the new key.</summary>
    private static void ApplySecretUpdate(TextBox box, string secretName, ref bool clearFlag)
    {
        if (string.IsNullOrWhiteSpace(secretName))
            return;
        if (clearFlag)
        {
            SecretStoreService.RemoveSecret(secretName);
            clearFlag = false;
            return;
        }
        var value = box.Text;
        if (string.IsNullOrWhiteSpace(value) || value == SecretMask)
            return;
        SecretStoreService.SetSecret(secretName, value);
        box.Text = SecretMask;
    }

    private static AgentCustomToolConfig CloneCustomTool(AgentCustomToolConfig source) => new()
    {
        Enabled = source.Enabled,
        Name = source.Name,
        Description = source.Description,
        CommandTemplate = source.CommandTemplate,
    };

    private static AgentMcpServerConfig CloneMcpServer(AgentMcpServerConfig source) => new()
    {
        Enabled = source.Enabled,
        Name = source.Name,
        Command = source.Command,
        Arguments = source.Arguments,
        WorkingDirectory = source.WorkingDirectory,
    };
}
