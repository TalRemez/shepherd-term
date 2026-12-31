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
        App.Args = args;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = GpuResourceCacheBytes() });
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
        return builder;
    }

    // Skia's GPU resource cache keeps unused scratch textures up to this budget; Avalonia's default is
    // ~28 MB and the cache sat at 25 MB with one pane. Resources in use (atlas pages, render targets)
    // are kept regardless, so a smaller budget only drops idle ones: 8 MB measured -6 to -9 MB private
    // bytes with no change in the --perf frame times. STERM_AVALONIA_GPU_CACHE_MB overrides (experiments).
    private static long GpuResourceCacheBytes() =>
        long.TryParse(Environment.GetEnvironmentVariable("STERM_AVALONIA_GPU_CACHE_MB"), out var mb) && mb >= 0 ? mb << 20 : 8L << 20;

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
