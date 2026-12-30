using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Integration;

namespace ShepherdTerm.Views;

/// <summary>
/// The "Claude Code integration" and "Codex integration" cards: install / repair / remove Shepherd Term's
/// hooks in the agents' own config files. The buttons act right away (they edit another program's
/// file, with a backup), independent of the window's Save.
/// </summary>
public partial class SettingsWindow
{
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

    private readonly ClaudeSettingsInstaller _claudeInstaller = new(ClaudeSettingsInstaller.DefaultSettingsPath());
    private readonly CodexConfigInstaller _codexInstaller = new(CodexConfigInstaller.DefaultConfigPath());
    private string? _stermExe;

    private void LoadIntegrationSettings()
    {
        _stermExe = StermExeLocator.Find();
        var exeText = _stermExe ?? "sterm.exe not found: install Shepherd Term first (scripts/install.ps1)";
        ClaudeIntegrationExeText.Text = exeText;
        CodexIntegrationExeText.Text = exeText;
        RefreshClaudeIntegration();
        RefreshCodexIntegration();
    }

    private void RefreshClaudeIntegration()
    {
        var status = _claudeInstaller.GetStatus(_stermExe);
        ClaudeIntegrationStatusText.Text = status.Describe();
        ClaudeIntegrationStatusText.Foreground = status.State is ClaudeHookState.Unreadable or ClaudeHookState.DifferentPath or ClaudeHookState.Partial
            ? ErrorBrush
            : (Brush)FindResource("ForegroundBrush");
        ClaudeIntegrationInstallButton.Content = status.CanRepair ? "Repair" : "Install";
        ClaudeIntegrationInstallButton.IsEnabled = _stermExe != null && status.State != ClaudeHookState.Unreadable;
        ClaudeIntegrationRemoveButton.IsEnabled = status.State is ClaudeHookState.Installed or ClaudeHookState.Partial or ClaudeHookState.DifferentPath;
        ClaudeBellCheck.IsChecked = status.TerminalBell;
        ClaudeBellCheck.IsEnabled = status.State != ClaudeHookState.Unreadable;
    }

    private void RefreshCodexIntegration()
    {
        var status = _codexInstaller.GetStatus(_stermExe);
        CodexIntegrationStatusText.Text = status.Describe();
        CodexIntegrationStatusText.Foreground = status.State is CodexNotifyState.Unreadable or CodexNotifyState.DifferentPath
            ? ErrorBrush
            : (Brush)FindResource("ForegroundBrush");
        CodexIntegrationInstallButton.Content = status.CanRepair ? "Repair" : "Install";
        CodexIntegrationInstallButton.IsEnabled = _stermExe != null && status.State is not (CodexNotifyState.Unreadable or CodexNotifyState.Custom);
        CodexIntegrationRemoveButton.IsEnabled = status.State is CodexNotifyState.Installed or CodexNotifyState.DifferentPath;
    }

    private static void ShowResult(TextBlock target, IntegrationResult result)
    {
        target.Text = result.BackupPath == null ? result.Message : $"{result.Message}. Backup: {result.BackupPath}";
        target.Foreground = result.Success ? (Brush)target.FindResource("ForegroundDimBrush") : ErrorBrush;
        if (!result.Success)
            MessageBox.Show(result.Message, "Shepherd Term integration", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ClaudeIntegrationInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_stermExe == null)
            return;
        ShowResult(ClaudeIntegrationResultText, _claudeInstaller.Install(_stermExe));
        RefreshClaudeIntegration();
    }

    private void ClaudeIntegrationRemove_Click(object sender, RoutedEventArgs e)
    {
        ShowResult(ClaudeIntegrationResultText, _claudeInstaller.Remove());
        RefreshClaudeIntegration();
    }

    private void ClaudeIntegrationOpen_Click(object sender, RoutedEventArgs e) => OpenConfigFile(_claudeInstaller.SettingsPath);

    private void ClaudeBell_Click(object sender, RoutedEventArgs e)
    {
        var memo = SettingsService.Current;
        // `sterm integrate claude --bell` may have remembered the old value while the app was running.
        var onDisk = SettingsService.ReadFile(SettingsService.DefaultPath);
        if (!memo.ClaudeNotifChannelRemembered && onDisk.ClaudeNotifChannelRemembered)
        {
            memo.ClaudeNotifChannelRemembered = true;
            memo.ClaudePreviousNotifChannel = onDisk.ClaudePreviousNotifChannel;
        }

        var result = ClaudeBellOption.Apply(_claudeInstaller, ClaudeBellCheck.IsChecked == true, memo, out var memoChanged);
        if (memoChanged)
            SettingsService.PatchFile(SettingsService.DefaultPath, memo, ClaudeBellOption.MemoKeys);
        ShowResult(ClaudeIntegrationResultText, result);
        RefreshClaudeIntegration();
    }

    private void CodexIntegrationInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_stermExe == null)
            return;
        ShowResult(CodexIntegrationResultText, _codexInstaller.Install(_stermExe));
        RefreshCodexIntegration();
    }

    private void CodexIntegrationRemove_Click(object sender, RoutedEventArgs e)
    {
        ShowResult(CodexIntegrationResultText, _codexInstaller.Remove());
        RefreshCodexIntegration();
    }

    private void CodexIntegrationOpen_Click(object sender, RoutedEventArgs e) => OpenConfigFile(_codexInstaller.ConfigPath);

    private static void OpenConfigFile(string path)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show($"{path} doesn't exist yet. Install creates it.", "Shepherd Term integration", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No app associated with .json / .toml.
            Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = false });
        }
    }
}
