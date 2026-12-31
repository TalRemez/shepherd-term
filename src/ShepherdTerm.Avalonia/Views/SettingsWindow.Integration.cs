using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Services.Integration;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The "Claude Code integration" and "Codex integration" cards: install / repair / remove Shepherd
/// Term's hooks in the agents' own config files (the installers back up and write atomically, and
/// touch only Shepherd Term's entries). The buttons act right away, independent of Save. The file
/// paths come from <see cref="SettingsWindowOptions"/> so tests only ever use temp files.
/// </summary>
public sealed partial class SettingsWindow
{
    private ClaudeSettingsInstaller? _claudeInstaller;
    private CodexConfigInstaller? _codexInstaller;
    private string? _stermExe;

    internal readonly TextBlock ClaudeStatusText = StatusText();
    internal readonly TextBlock ClaudeExeText = ExeText();
    internal readonly TextBlock ClaudeResultText = ResultText();
    internal readonly Button ClaudeInstallButton = SettingsKit.Button("Install");
    internal readonly Button ClaudeRemoveButton = SettingsKit.Button("Remove");
    internal readonly CheckBox ClaudeBellCheck = SettingsKit.Check("Ask Claude Code to ring the terminal bell when it needs me");
    internal readonly TextBlock CodexStatusText = StatusText();
    internal readonly TextBlock CodexExeText = ExeText();
    internal readonly TextBlock CodexResultText = ResultText();
    internal readonly Button CodexInstallButton = SettingsKit.Button("Install");
    internal readonly Button CodexRemoveButton = SettingsKit.Button("Remove");

    internal ClaudeSettingsInstaller ClaudeInstaller => _claudeInstaller ??= new(_options.ClaudeSettingsPath ?? ClaudeSettingsInstaller.DefaultSettingsPath());
    internal CodexConfigInstaller CodexInstaller => _codexInstaller ??= new(_options.CodexConfigPath ?? CodexConfigInstaller.DefaultConfigPath());

    private static TextBlock StatusText() => new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
    private static TextBlock ExeText() => new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
    private static TextBlock ResultText() => new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(SettingsKit.LabelWidth, 0, 0, 0) };

    private Border BuildClaudeIntegrationCard()
    {
        ClaudeInstallButton.Click += (_, _) => ClaudeInstall();
        ClaudeRemoveButton.Click += (_, _) => ClaudeRemove();
        var open = SettingsKit.Button("Open settings file");
        open.Click += async (_, _) => await OpenConfigFileAsync(ClaudeInstaller.SettingsPath);
        ClaudeBellCheck.IsCheckedChanged += (_, _) =>
        {
            if (!_loadingIntegration)
                ClaudeBellChanged();
        };
        var buttons = SettingsKit.Horizontal(ClaudeInstallButton, ClaudeRemoveButton, open);
        buttons.Margin = new Thickness(SettingsKit.LabelWidth, 0, 0, 8);
        return SettingsKit.Card("Claude Code integration",
            "Connects Claude Code to Shepherd Term: 5 async hooks (session start, prompt, needs input, stop, session end) run sterm hook, so panes show exactly " +
            "when Claude works, waits or needs you, and sessions resume after a restart. Async, so Claude never waits for Shepherd Term. Edits ~/.claude/settings.json " +
            "safely: backup first, only Shepherd Term's entries. Same as: sterm integrate claude --bell",
            SettingsKit.Row("Status", ClaudeStatusText, bottom: 8),
            SettingsKit.Row("Hooks run", ClaudeExeText, bottom: 8),
            buttons,
            SettingsKit.Row("Bell", ClaudeBellCheck, bottom: 4),
            ClaudeResultText);
    }

    private Border BuildCodexIntegrationCard()
    {
        CodexInstallButton.Click += (_, _) => CodexInstall();
        CodexRemoveButton.Click += (_, _) => CodexRemove();
        var open = SettingsKit.Button("Open settings file");
        open.Click += async (_, _) => await OpenConfigFileAsync(CodexInstaller.ConfigPath);
        var buttons = SettingsKit.Horizontal(CodexInstallButton, CodexRemoveButton, open);
        buttons.Margin = new Thickness(SettingsKit.LabelWidth, 0, 0, 8);
        return SettingsKit.Card("Codex integration",
            "Adds notify = [sterm, hook, --agent, codex] to ~/.codex/config.toml, so a finished Codex turn shows as idle. Codex runs only one notify program: " +
            "an existing one is left alone. Same as: sterm integrate codex",
            SettingsKit.Row("Status", CodexStatusText, bottom: 8),
            SettingsKit.Row("Hooks run", CodexExeText, bottom: 8),
            buttons,
            CodexResultText);
    }

    private bool _loadingIntegration;

    private void LoadIntegrationSettings()
    {
        _stermExe = _options.LocateStermExe != null ? _options.LocateStermExe() : StermExeLocator.Find();
        var exeText = _stermExe ?? $"{StermExeLocator.ExeNameFor(HostOs.Current)} not found: install Shepherd Term first";
        ClaudeExeText.Text = exeText;
        CodexExeText.Text = exeText;
        ClaudeExeText.Foreground = CodexExeText.Foreground = SettingsKit.ForegroundDim;
        RefreshClaudeIntegration();
        RefreshCodexIntegration();
    }

    internal void RefreshClaudeIntegration()
    {
        var status = ClaudeInstaller.GetStatus(_stermExe);
        bool problem = status.State is ClaudeHookState.Unreadable or ClaudeHookState.DifferentPath or ClaudeHookState.Partial;
        // A problem is spelled out in the text ("⚠ …"), the orange is only an extra cue.
        ClaudeStatusText.Text = (problem ? "⚠ " : "") + status.Describe();
        ClaudeStatusText.Foreground = problem ? SettingsKit.Warning : SettingsKit.Foreground;
        ClaudeInstallButton.Content = status.CanRepair ? "Repair" : "Install";
        ClaudeInstallButton.IsEnabled = _stermExe != null && status.State != ClaudeHookState.Unreadable;
        ClaudeRemoveButton.IsEnabled = status.State is ClaudeHookState.Installed or ClaudeHookState.Partial or ClaudeHookState.DifferentPath;
        _loadingIntegration = true;
        ClaudeBellCheck.IsChecked = status.TerminalBell;
        _loadingIntegration = false;
        ClaudeBellCheck.IsEnabled = status.State != ClaudeHookState.Unreadable;
    }

    internal void RefreshCodexIntegration()
    {
        var status = CodexInstaller.GetStatus(_stermExe);
        bool problem = status.State is CodexNotifyState.Unreadable or CodexNotifyState.DifferentPath;
        CodexStatusText.Text = (problem ? "⚠ " : "") + status.Describe();
        CodexStatusText.Foreground = problem ? SettingsKit.Warning : SettingsKit.Foreground;
        CodexInstallButton.Content = status.CanRepair ? "Repair" : "Install";
        CodexInstallButton.IsEnabled = _stermExe != null && status.State is not (CodexNotifyState.Unreadable or CodexNotifyState.Custom);
        CodexRemoveButton.IsEnabled = status.State is CodexNotifyState.Installed or CodexNotifyState.DifferentPath;
    }

    private void ShowResult(TextBlock target, IntegrationResult result)
    {
        target.Text = (result.Success ? "" : "⚠ ") + (result.BackupPath == null ? result.Message : $"{result.Message}. Backup: {result.BackupPath}");
        target.Foreground = result.Success ? SettingsKit.ForegroundDim : SettingsKit.Warning;
    }

    internal void ClaudeInstall()
    {
        if (_stermExe == null)
            return;
        ShowResult(ClaudeResultText, ClaudeInstaller.Install(_stermExe));
        RefreshClaudeIntegration();
    }

    internal void ClaudeRemove()
    {
        ShowResult(ClaudeResultText, ClaudeInstaller.Remove());
        RefreshClaudeIntegration();
    }

    private void ClaudeBellChanged()
    {
        var memo = SettingsService.Current;
        // `sterm integrate claude --bell` may have remembered the old value while the app was running.
        var onDisk = SettingsService.ReadFile(SettingsService.DefaultPath);
        if (!memo.ClaudeNotifChannelRemembered && onDisk.ClaudeNotifChannelRemembered)
        {
            memo.ClaudeNotifChannelRemembered = true;
            memo.ClaudePreviousNotifChannel = onDisk.ClaudePreviousNotifChannel;
        }
        var result = ClaudeBellOption.Apply(ClaudeInstaller, ClaudeBellCheck.IsChecked == true, memo, out var memoChanged);
        if (memoChanged)
            SettingsService.PatchFile(SettingsService.DefaultPath, memo, ClaudeBellOption.MemoKeys);
        ShowResult(ClaudeResultText, result);
        RefreshClaudeIntegration();
    }

    internal void CodexInstall()
    {
        if (_stermExe == null)
            return;
        ShowResult(CodexResultText, CodexInstaller.Install(_stermExe));
        RefreshCodexIntegration();
    }

    internal void CodexRemove()
    {
        ShowResult(CodexResultText, CodexInstaller.Remove());
        RefreshCodexIntegration();
    }

    private async Task OpenConfigFileAsync(string path)
    {
        if (!File.Exists(path))
        {
            await SettingsKit.ShowMessageAsync(this, "Shepherd Term integration", $"{path} doesn't exist yet. Install creates it.");
            return;
        }
        // The platform's default app for .json / .toml (Explorer, Finder / open, xdg-open).
        if (Launcher is { } launcher && await launcher.LaunchFileInfoAsync(new FileInfo(path)))
            return;
        await SettingsKit.ShowMessageAsync(this, "Shepherd Term integration", $"No app is associated with this file. Its path: {path}");
    }
}
