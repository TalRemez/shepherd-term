using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Updates;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// App glue for the update check (port of the WPF UpdateHub): runs <see cref="UpdateService"/> on a
/// timer (30 s after startup, then every 4 h, only when "Check for updates automatically" is on) and
/// shows the <see cref="UpdateBanner"/> in the window's top banner host. Nothing is ever installed
/// without the user clicking Update; the download, checksum rules and daemon consent are Core's
/// (<see cref="UpdateDownloader"/>, <see cref="UpdaterDaemonPolicy"/>, <see cref="UpdaterScriptBuilder"/>).
/// <para>
/// Installing works only on Windows, from an installed Shepherd Term folder (the release zip and the
/// PowerShell updater are Windows-only). Elsewhere, and from a build folder, the check still runs
/// (it only reads GitHub's latest release) and the banner offers the release page, never a download.
/// </para>
/// </summary>
public static class UpdateHub
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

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

    // Core reports Unsupported off Windows (no Windows-only download there). Here the check itself is
    // wanted on every OS: it only reads the latest release; CanInstall gates everything else.
    public static UpdateService Service { get; } = new(Http, CurrentVersion, () => SettingsService.Current) { IsSupported = true };

    private static string InstallDirectory => AppContext.BaseDirectory.TrimEnd('\\', '/');

    /// <summary>
    /// The Update button is offered only on Windows, outside a build folder, in a folder that holds
    /// an installed Shepherd Term (the updater replaces that folder with the release zip and restarts
    /// <see cref="UpdaterScriptBuilder.AppExe"/>).
    /// </summary>
    public static bool CanInstall => CanInstallIn(InstallDirectory, OperatingSystem.IsWindows());

    internal static bool CanInstallIn(string installDirectory, bool isWindows) =>
        isWindows
        && !UpdaterScriptBuilder.IsDevelopmentBuild(installDirectory)
        && File.Exists(Path.Combine(installDirectory, UpdaterScriptBuilder.AppExe));

    private static Window? _window;
    private static Panel? _host;
    private static DispatcherTimer? _timer;
    private static UpdateBanner? _banner;
    private static bool _checking;
    private static bool _updating;

    /// <summary>The banner, once shown (tests).</summary>
    internal static UpdateBanner? Banner => _banner;

    /// <summary>Startup hook (window opened): starts the periodic check; the banner goes into <paramref name="bannerHost"/>.</summary>
    public static void AttachWindow(Window window, Panel bannerHost)
    {
        _window = window;
        _host = bannerHost;
        if (_timer != null)
            return;
        // IsCheckDue holds the 30 s startup delay, the 4 h interval and the rate-limit back-off.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += async (_, _) =>
        {
            if (_checking || _updating || !Service.IsCheckDue())
                return;
            await CheckAsync(manual: false);
        };
        _timer.Start();
    }

    /// <summary>"Check for updates" (palette): checks now and says the result.</summary>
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
        await MessageAsync("Check for updates", text, yesNo: false);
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

    /// <summary>Shows the banner for a release (UI thread).</summary>
    internal static void ShowBanner(ReleaseInfo release)
    {
        if (_host == null)
            return;
        if (_banner == null)
        {
            _banner = new UpdateBanner();
            _banner.UpdateRequested += () => _ = UpdateAsync();
            _banner.NotesRequested += () => _ = OpenReleasePageAsync(_banner.Release);
            _banner.SkipRequested += SkipCurrent;
            _banner.Dismissed += HideBanner;
            _host.Children.Add(_banner);
        }
        _banner.ShowRelease(release, CanInstall);
        _banner.IsVisible = true;
    }

    private static void HideBanner()
    {
        if (_banner != null && !_updating)
            _banner.IsVisible = false;
    }

    private static void SkipCurrent()
    {
        if (_banner?.Release is not { } release)
            return;
        UpdateService.Skip(SettingsService.Current, release);
        SettingsService.Save();
        HideBanner();
    }

    /// <summary>The release's GitHub page, only as an https link.</summary>
    internal static Uri? ReleasePage(ReleaseInfo? release) =>
        release != null && Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;

    private static async Task OpenReleasePageAsync(ReleaseInfo? release)
    {
        if (ReleasePage(release) is not { } uri || _window == null)
            return;
        try { await _window.Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { Debug.WriteLine($"[Update] open release page failed: {ex.Message}"); }
    }

    private static async Task UpdateAsync()
    {
        if (_updating || _banner?.Release is not { } release || _window == null)
            return;
        if (!CanInstall)
        {
            // The button isn't offered then; keep it safe anyway.
            await OpenReleasePageAsync(release);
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
                download.ExtractedDirectory, InstallDirectory, Environment.ProcessId, action.Value,
                Path.Combine(Path.GetTempPath(), "sterm-update.log"), release.Version.ToString()));

            // Start the updater only once the window really closed (the session is saved in OnClosing).
            var window = _window;
            void OnClosed(object? sender, EventArgs e)
            {
                try { Process.Start(UpdaterScriptBuilder.CreateStartInfo(scriptPath)); }
                catch (Exception ex) { Debug.WriteLine($"[Update] updater failed to start: {ex.Message}"); }
                (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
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
        var client = AppServices.Daemon;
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

        // Ask first (async dialog), then let the policy decide; the answer is only used when it asks.
        bool? confirmed = null;
        if (client.IsConnected && live != 0)
            confirmed = await MessageAsync("Update Shepherd Term", UpdaterDaemonPolicy.RestartWarning + "\n\nUpdate now?", yesNo: true);
        return UpdaterDaemonPolicy.Decide(client.IsConnected, live, () => confirmed == true);
    }

    /// <summary>A small modal message (OK, or Yes/No with No as the default). True = OK/Yes.</summary>
    private static async Task<bool> MessageAsync(string title, string text, bool yesNo)
    {
        if (_window == null)
            return false;
        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = yesNo ? "Yes" : "OK", MinWidth = 80, IsDefault = !yesNo, HorizontalContentAlignment = HorizontalAlignment.Center };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { ok } };
        ok.Click += (_, _) => dialog.Close(true);
        if (yesNo)
        {
            var no = new Button { Content = "No", MinWidth = 80, IsDefault = true, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
            no.Click += (_, _) => dialog.Close(false);
            buttons.Children.Add(no);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = text, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                buttons,
            },
        };
        return await dialog.ShowDialog<bool>(_window);
    }
}
