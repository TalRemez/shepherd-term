using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ShepherdTerm.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Services;

/// <summary>
/// App glue for the update check: runs <see cref="UpdateService"/> on a timer (30 s after startup,
/// then every 24 h, only when "Check for updates automatically" is on), shows the
/// <see cref="UpdateBanner"/> over the main window, and on the user's "Update" downloads and
/// verifies the release, settles the daemon question and hands over to the generated updater
/// script. Nothing is ever installed without the user clicking Update.
/// </summary>
public static class UpdateHub
{
    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    public static SemVersion CurrentVersion { get; } =
        SemVersion.FromAssembly(typeof(UpdateHub).Assembly) ?? SemVersion.Parse("0.0.0")!;

    /// <summary>"1.2.3 (abc1234)": the version plus the commit the SDK appended to AssemblyInformationalVersion.</summary>
    public static string DisplayVersion
    {
        get
        {
            var info = typeof(UpdateHub).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var plus = info.IndexOf('+');
            var commit = plus >= 0 ? info[(plus + 1)..] : "";
            return commit.Length > 0 ? $"{CurrentVersion} ({commit[..Math.Min(7, commit.Length)]})" : CurrentVersion.ToString();
        }
    }

    public static UpdateService Service { get; } = new(Http, CurrentVersion, () => SettingsService.Current);

    private static Window? _window;
    private static DispatcherTimer? _timer;
    private static UpdateBanner? _banner;
    private static bool _checking;
    private static bool _updating;

    /// <summary>Startup hook (MainWindow.OnLoaded): starts the periodic check.</summary>
    public static void AttachWindow(Window window)
    {
        _window = window;
        if (_timer != null)
            return;
        // IsCheckDue holds the 30 s startup delay, the 24 h interval and rate-limit back-off.
        _timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += async (_, _) =>
        {
            if (_checking || _updating || !Service.IsCheckDue())
                return;
            await CheckAsync(manual: false);
        };
        _timer.Start();
    }

    /// <summary>Help → Check for updates now.</summary>
    public static async Task CheckNowAsync()
    {
        if (_checking)
            return;
        var result = await CheckAsync(manual: true);
        if (result == null || result.Status == UpdateCheckStatus.UpdateAvailable)
            return;
        var text = result.Status switch
        {
            UpdateCheckStatus.UpToDate => $"You're running the latest version of Shepherd Term ({DisplayVersion}).",
            _ => (result.Message ?? "The update check failed.") + $"\n\nRunning Shepherd Term {DisplayVersion}.",
        };
        MessageBox.Show(_window ?? Application.Current.MainWindow, text, "Check for updates", MessageBoxButton.OK,
            result.Status == UpdateCheckStatus.UpToDate ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private static async Task<UpdateCheckResult?> CheckAsync(bool manual)
    {
        _checking = true;
        try
        {
            var result = await Service.CheckAsync(manual);
            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Release != null)
                ShowBanner(result.Release);
            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Update] check failed: {ex}");
            return null;
        }
        finally
        {
            _checking = false;
        }
    }

    private static void ShowBanner(ReleaseInfo release)
    {
        if (_window == null)
            return;
        if (_banner == null)
        {
            if (_window.FindName("WindowBorder") is not Border { Child: Grid root })
                return;
            _banner = new UpdateBanner
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 16, 36),
            };
            Grid.SetRow(_banner, Math.Max(0, root.RowDefinitions.Count - 1));
            Panel.SetZIndex(_banner, 1000);
            _banner.UpdateRequested += () => _ = UpdateAsync();
            _banner.NotesRequested += () => OpenReleaseNotes(_banner.Release);
            _banner.SkipRequested += SkipCurrent;
            _banner.Dismissed += HideBanner;
            root.Children.Add(_banner);
        }
        _banner.ShowRelease(release);
        _banner.Visibility = Visibility.Visible;
    }

    private static void HideBanner()
    {
        if (_banner != null && !_updating)
            _banner.Visibility = Visibility.Collapsed;
    }

    private static void SkipCurrent()
    {
        if (_banner?.Release is not { } release)
            return;
        UpdateService.Skip(SettingsService.Current, release);
        SettingsService.Save();
        HideBanner();
    }

    private static void OpenReleaseNotes(ReleaseInfo? release)
    {
        if (release == null || string.IsNullOrEmpty(release.HtmlUrl))
            return;
        try { Process.Start(new ProcessStartInfo(release.HtmlUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Debug.WriteLine($"[Update] open notes failed: {ex.Message}"); }
    }

    private static async Task UpdateAsync()
    {
        if (_updating || _banner?.Release is not { } release || _window == null)
            return;

        var installDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (UpdaterScriptBuilder.IsDevelopmentBuild(installDir))
        {
            MessageBox.Show(_window, $"This Shepherd Term runs from a build folder ({installDir}).\n\nUpdate your clone with git and scripts\\install.ps1 instead. Opening the release page.",
                "Update Shepherd Term", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenReleaseNotes(release);
            return;
        }

        _updating = true;
        try
        {
            _banner.ShowBusy($"Downloading and verifying Shepherd Term {release.Version}…");
            var workDir = Path.Combine(Path.GetTempPath(), $"sterm-update-{release.Version}");
            var download = await new UpdateDownloader(Http, CurrentVersion).DownloadAsync(release, workDir);
            if (!download.Success || download.ExtractedDirectory == null)
            {
                _banner.ShowError(download.Error ?? "The download failed.");
                return;
            }

            var action = await DecideDaemonActionAsync();
            if (action == null)
            {
                _banner.ShowError("Update cancelled. Your sessions keep running.");
                return;
            }

            var scriptPath = Path.Combine(workDir, "update.ps1");
            UpdaterScriptBuilder.Write(scriptPath, new UpdaterScriptOptions(
                download.ExtractedDirectory, installDir, Environment.ProcessId, action.Value,
                Path.Combine(Path.GetTempPath(), "sterm-update.log"), release.Version.ToString()));

            // Start the updater only once the window really closed (the session is saved in OnClosing).
            var window = _window;
            void OnClosed(object? sender, EventArgs e)
            {
                try { Process.Start(UpdaterScriptBuilder.CreateStartInfo(scriptPath)); }
                catch (Exception ex) { Debug.WriteLine($"[Update] updater failed to start: {ex.Message}"); }
                Application.Current.Shutdown();
            }
            window.Closed += OnClosed;
            _banner.ShowBusy($"Restarting into Shepherd Term {release.Version}…");
            window.Close();
            if (window.IsVisible)
            {
                // Closing was cancelled: don't run the updater on some later close.
                window.Closed -= OnClosed;
                _banner.ShowError("Update cancelled: Shepherd Term did not close.");
            }
        }
        catch (Exception ex)
        {
            _banner?.ShowError($"Update failed ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            _updating = false;
        }
    }

    private static async Task<UpdaterDaemonAction?> DecideDaemonActionAsync()
    {
        var client = App.DaemonClient;
        int? live = null;
        if (client.IsConnected)
        {
            try
            {
                var sessions = await client.ListSessionsAsync();
                live = sessions.Count(s => s.IsRunning);
                // An empty answer while panes are attached means the request failed: don't assume idle.
                if (live == 0 && client.AttachedPanes.Count > 0)
                    live = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Update] session list failed: {ex.Message}");
            }
        }

        return UpdaterDaemonPolicy.Decide(client.IsConnected, live, () =>
            MessageBox.Show(_window!, UpdaterDaemonPolicy.RestartWarning + "\n\nUpdate now?", "Update Shepherd Term",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    }
}
