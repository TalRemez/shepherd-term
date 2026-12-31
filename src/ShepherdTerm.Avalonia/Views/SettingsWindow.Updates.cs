using Avalonia;
using Avalonia.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The "Updates" card in Behavior. Releases ship a win-x64 zip and a PowerShell updater only, so the
/// card is offered on Windows; elsewhere it says so and the update keys are left untouched.
/// "Check now" only reports (it never downloads or installs anything).
/// </summary>
public sealed partial class SettingsWindow
{
    internal const string UpdatesUnsupportedText = "Updates are Windows-only in this preview: get new versions of the macOS/Linux build from the releases page.";

    internal readonly CheckBox UpdateAutoCheck = SettingsKit.Check("Check for updates automatically");
    internal readonly TextBox UpdateRepoBox = SettingsKit.Text();
    internal readonly TextBox UpdateSkippedBox = SettingsKit.Text(width: 120);
    internal readonly TextBlock UpdateRepoError = new() { Text = "⚠ Expected owner/name, e.g. TalRemez/shepherd-term. The previous value is kept.", FontSize = 11, IsVisible = false };
    internal readonly TextBlock UpdateCheckText = new() { FontSize = 12, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(SettingsKit.LabelWidth, 4, 0, 0) };

    internal bool UpdatesSupported => _options.UpdatesSupported ?? OperatingSystem.IsWindows();

    private Border BuildUpdatesCard()
    {
        var intro = $"Running Shepherd Term {SemVersion.CurrentText}. ";
        if (!UpdatesSupported)
            return SettingsKit.Card("Updates", intro + UpdatesUnsupportedText);

        UpdateRepoError.Foreground = SettingsKit.Warning;
        UpdateRepoError.Margin = new Thickness(SettingsKit.LabelWidth, -6, 0, 8);
        ToolTip.SetTip(UpdateRepoBox, "GitHub owner/name whose releases are checked (for forks).");
        UpdateRepoBox.TextChanged += (_, _) =>
        {
            var text = UpdateRepoBox.Text?.Trim() ?? "";
            UpdateRepoError.IsVisible = text.Length != 0 && !UpdateService.IsValidRepository(text);
        };
        ToolTip.SetTip(UpdateSkippedBox, "Automatic checks don't offer this version. Clear it to be asked again.");
        UpdateSkippedBox.Margin = new Thickness(0, 0, 8, 0);
        var clear = SettingsKit.Button("Clear");
        clear.Click += (_, _) => UpdateSkippedBox.Text = "";
        var check = SettingsKit.Button("Check now");
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            UpdateCheckText.Text = "Checking…";
            UpdateCheckText.Text = await CheckForUpdateAsync();
            check.IsEnabled = true;
        };
        UpdateCheckText.Foreground = SettingsKit.ForegroundDim;
        return SettingsKit.Card("Updates",
            intro + "Shepherd Term asks GitHub for a newer release and shows a notice; it only installs when you click Update.",
            SettingsKit.Row("Automatic check", UpdateAutoCheck),
            SettingsKit.Row("Repository", UpdateRepoBox),
            UpdateRepoError,
            SettingsKit.Row("Skipped version", SettingsKit.Horizontal(UpdateSkippedBox, clear, check), bottom: 0),
            UpdateCheckText);
    }

    /// <summary>One manual check against the repository in the form (reports only).</summary>
    private async Task<string> CheckForUpdateAsync()
    {
        var repo = UpdateRepoBox.Text?.Trim() ?? "";
        var probe = new ShepherdSettings { UpdateRepository = UpdateService.IsValidRepository(repo) ? repo : UpdateService.EffectiveRepository(SettingsService.Current) };
        using var http = new HttpClient();
        var current = SemVersion.Parse(SemVersion.CurrentText) ?? SemVersion.Parse("0.0.0")!;
        var result = await new UpdateService(http, current, () => probe).CheckAsync(manual: true);
        return result.Status switch
        {
            UpdateCheckStatus.UpToDate => "You're up to date.",
            UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.Skipped => $"Version {result.Release?.Version} is available (install it from the update notice or the releases page).",
            UpdateCheckStatus.NoRelease => "The repository has no published release.",
            UpdateCheckStatus.RateLimited => "GitHub's rate limit was hit; try again later.",
            UpdateCheckStatus.Unsupported => UpdatesUnsupportedText,
            _ => "⚠ Check failed" + (string.IsNullOrEmpty(result.Message) ? "." : $": {result.Message}"),
        };
    }

    private void LoadUpdateSettings(ShepherdSettings s)
    {
        UpdateAutoCheck.IsChecked = s.CheckForUpdatesAutomatically;
        UpdateRepoBox.Text = UpdateService.EffectiveRepository(s);
        UpdateSkippedBox.Text = s.SkippedUpdateVersion ?? "";
        UpdateRepoError.IsVisible = false;
    }

    private void SaveUpdateSettings(ShepherdSettings s)
    {
        if (!UpdatesSupported)
            return;
        s.CheckForUpdatesAutomatically = UpdateAutoCheck.IsChecked == true;
        var repo = (UpdateRepoBox.Text ?? "").Trim();
        // An invalid repository keeps the previous value rather than breaking the check.
        if (repo.Length == 0)
            s.UpdateRepository = UpdateService.DefaultRepository;
        else if (UpdateService.IsValidRepository(repo))
            s.UpdateRepository = repo;
        var skipped = (UpdateSkippedBox.Text ?? "").Trim();
        s.SkippedUpdateVersion = SemVersion.TryParse(skipped, out var v) ? v.ToString() : "";
    }
}
