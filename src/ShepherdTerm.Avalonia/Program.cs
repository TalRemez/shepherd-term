using Avalonia;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Services.StartupLog.Mark("Main");
        // First, before anything creates files in the data folder (same rule as the WPF app).
        ShepherdPaths.EnsureMigrated();
        Services.StartupLog.Mark("data folder ready");
        // macOS from Finder/the Dock: launchd's minimal PATH, maybe no $SHELL. Read the login
        // shell's in the background; the daemon connect waits for it (shells inherit it).
        AppServices.StartLoginEnvironment();
        App.Args = args;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
        if (OperatingSystem.IsWindows())
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = RenderingModeFromEnvironment(),
                CompositionMode = CompositionModeFromEnvironment(),
                ShouldRenderOnUIThread = Environment.GetEnvironmentVariable("STERM_AVALONIA_UITHREAD_RENDER") == "1",
                // A DXGI composition swapchain instead of DComp virtual surfaces: one vblank less from
                // "frame drawn" to "on screen" (measured with bench/perf/screen-latency: ~44 → ~30 ms
                // keystroke → echo on screen, at parity with the WPF app). STERM_AVALONIA_SWAPCHAIN=0 turns it off.
                UseCompositionSwapChain = Environment.GetEnvironmentVariable("STERM_AVALONIA_SWAPCHAIN") != "0",
            });
        }
        if (OperatingSystem.IsMacOS())
        {
            // The app menu is built in App.SetMacAppMenu (with "Quit Shepherd Term" and the app's
            // own shutdown path) instead of Avalonia's default About/Hide/Quit items.
            builder = builder.With(new MacOSPlatformOptions { DisableDefaultApplicationMenuItems = true });
        }
        return builder;
    }

    // STERM_AVALONIA_RENDERING=angle|wgl|vulkan|software and STERM_AVALONIA_COMPOSITION=
    // winui|dcomp|lowlatency|redirection select Avalonia's Win32 GPU backend (perf experiments).
    private static IReadOnlyList<Win32RenderingMode> RenderingModeFromEnvironment() =>
        Environment.GetEnvironmentVariable("STERM_AVALONIA_RENDERING")?.ToLowerInvariant() switch
        {
            "wgl" => [Win32RenderingMode.Wgl, Win32RenderingMode.Software],
            "vulkan" => [Win32RenderingMode.Vulkan, Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            "software" => [Win32RenderingMode.Software],
            _ => [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
        };

    private static IReadOnlyList<Win32CompositionMode> CompositionModeFromEnvironment() =>
        Environment.GetEnvironmentVariable("STERM_AVALONIA_COMPOSITION")?.ToLowerInvariant() switch
        {
            "dcomp" => [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
            "lowlatency" => [Win32CompositionMode.LowLatencyDxgiSwapChain, Win32CompositionMode.RedirectionSurface],
            "redirection" => [Win32CompositionMode.RedirectionSurface],
            "winui" => [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
            // DirectComposition first: its render loop ticks on DComp's vsync-aligned commit
            // completion; WinUI composition's RequestCommitAsync cadence measured ~2 frames slower.
            _ => [Win32CompositionMode.DirectComposition, Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface],
        };
}
