using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace ShepherdTerm.UiTests;

/// <summary>
/// Runs test bodies on a dedicated STA thread that owns a WPF Dispatcher.
/// </summary>
internal static class Sta
{
    public static void Run(Action action) => Run<object?>(() => { action(); return null; });

    public static T Run<T>(Func<T> func)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("STA test body did not finish within 60s.");

        error?.Throw();
        return result;
    }

    /// <summary>Processes all queued dispatcher work up to (and including) the given priority.</summary>
    public static void DoEvents(DispatcherPriority priority = DispatcherPriority.Background)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
