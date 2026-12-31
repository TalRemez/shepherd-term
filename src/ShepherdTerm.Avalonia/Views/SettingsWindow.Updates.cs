using Avalonia;
using Avalonia.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// The "Updates" card in Behavior, on every OS. Only Windows installs in-app (win-x64 zip + the
/// PowerShell updater); on macOS/Linux the notice links this computer's package
/// (<see cref="UpdatePlatform"/>) and the release page, opened in the browser.
/// "Check now" only reports (it never downloads or installs anything).
/// </summary>
public sealed partial class SettingsWindow
{
    internal const string UpdatesUnsupportedText = "Updates are not available for this build: get new versions from the releases page.";
    internal const string UpdatesLinkOnlyText = "Shepherd Term asks GitHub for a newer release and shows a notice with the download for this computer; it never downloads or installs anything itself.";

    internal readonly CheckBox UpdateAutoCheck = SettingsKit.Check("Check for updates automatically");
    internal readonly TextBox UpdateRepoBox = SettingsKit.Text();
    internal readonly TextBox UpdateSkippedBox = SettingsKit.Text(width: 120);
    internal readonly TextBlock UpdateRepoError = new() { Text = "⚠ Expected owner/name, e.g. TalRemez/shepherd-term. The previous value is kept.", FontSize = 11, IsVisible = false };
    internal readonly TextBlock UpdateCheckText = new() { FontSize = 12, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(SettingsKit.LabelWidth, 4, 0, 0) };

    /// <summary>Whether this OS installs updates in-app (Windows); elsewhere updates are links only.</summary>
    internal bool UpdatesSupported => _options.UpdatesSupported ?? OperatingSystem.IsWindows();

    /// <summary>This computer's release RID (null: no package is published for it).</summary>
    internal string? UpdateRid => _options.UpdateRid != null ? _options.UpdateRid() : UpdatePlatform.CurrentRid;

    private Border BuildUpdatesCard()
    {
        var intro = $"Running Shepherd Term {SemVersion.CurrentText}. ";
        if (!UpdatesSupported && UpdateRid == null)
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
            intro + (UpdatesSupported
                ? "Shepherd Term asks GitHub for a newer release and shows a notice; it only installs when you click Update."
                : UpdatesLinkOnlyText),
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
        // The check only reads the latest release, so it runs on every OS (like UpdateHub's).
        var result = await new UpdateService(http, current, () => probe) { IsSupported = true }.CheckAsync(manual: true);
        return CheckResultText(result, UpdatesSupported, UpdateRid);
    }

    /// <summary>What "Check now" says. Off Windows an available version names this computer's package.</summary>
    internal static string CheckResultText(UpdateCheckResult result, bool installsInApp, string? rid)
    {
        return result.Status switch
        {
            UpdateCheckStatus.UpToDate => "You're up to date.",
            UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.Skipped when installsInApp => $"Version {result.Release?.Version} is available (install it from the update notice or the releases page).",
            UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.Skipped when result.Release != null && UpdatePlatform.PackageFor(result.Release, rid) is { } package =>
                $"Version {result.Release.Version} is available: download {package.Name} from the update notice or the releases page.",
            UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.Skipped => $"Version {result.Release?.Version} is available on the releases page.",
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
        if (!UpdatesSupported && UpdateRid == null)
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
