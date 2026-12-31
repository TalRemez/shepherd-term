using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// <c>--screenshot &lt;file.png&gt; [--screenshot-after &lt;ms&gt;]</c>: saves this app's own window (its
/// composition tree, GPU terminal included) as PNG and exits. For UI checks on machines and CI
/// runners where nobody can look at the screen; it never captures anything but this window.
/// </summary>
public static class SelfScreenshot
{
    public static void ArmIfRequested(Window window, string[] args)
    {
        int i = Array.IndexOf(args, "--screenshot");
        if (i < 0 || i + 1 >= args.Length)
            return;
        var path = Path.GetFullPath(args[i + 1]);
        int delay = 4000;
        int j = Array.IndexOf(args, "--screenshot-after");
        if (j >= 0 && j + 1 < args.Length && int.TryParse(args[j + 1], out var ms))
            delay = ms;
        window.Opened += (_, _) => DispatcherTimer.RunOnce(async () =>
        {
            try
            {
                var visual = ElementComposition.GetElementVisual(window);
                if (visual != null)
                {
                    using var bmp = await visual.Compositor.CreateCompositionVisualSnapshot(visual, window.RenderScaling);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    bmp.Save(path, new PngBitmapEncoderOptions());
                }
            }
            catch (Exception ex)
            {
                AppServices.Log($"[Screenshot] failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromMilliseconds(delay));
    }
}
