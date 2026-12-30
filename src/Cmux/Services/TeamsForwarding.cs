using System.Windows;
using System.Windows.Threading;
using Cmux.Core.Models;
using Cmux.Core.Services;

namespace Cmux.Services;

/// <summary>
/// The stateless half of <see cref="TeamsNotificationBridge"/>: notification → context → Teams
/// service, and the question provider. Kept free of the bridge's static services (real state,
/// log and webhook) so tests can drive the exact same path with their own instances.
/// </summary>
internal static class TeamsForwarding
{
    /// <summary>Issues a question for a pane notification (null for pane-less ones).</summary>
    public static Func<TerminalNotification, TeamsNotificationContext, string?> QuestionProvider(TeamsAskService ask) =>
        (notification, context) =>
            string.IsNullOrEmpty(notification.PaneId)
                ? null
                : ask.IssueQuestion(
                    new TeamsPaneRef(notification.WorkspaceId, notification.SurfaceId, notification.PaneId),
                    context.WorkspaceName,
                    context.PaneTitle)?.Id;

    /// <summary>
    /// Writes an ERROR line (exception type + redacted message) to the inbound log. Used instead of
    /// silent catches so a broken Teams path always leaves a trace.
    /// </summary>
    public static void LogError(TeamsAskLog? log, string where, Exception ex)
    {
        try { log?.Write($"ERROR {where}: {TeamsNotificationService.DescribeError(ex)}"); }
        catch { /* logging must never throw */ }
    }

    /// <summary>
    /// Resolves the context on the UI thread (any thread may call this) and hands the notification
    /// to <paramref name="service"/>. A context that fails to resolve is logged and replaced by a
    /// minimal one: the notification is still forwarded rather than silently dropped.
    /// </summary>
    public static void Forward(
        TerminalNotification notification,
        Dispatcher dispatcher,
        TeamsNotificationService service,
        Func<TerminalNotification, TeamsNotificationContext> resolveContext,
        TeamsAskLog? log)
    {
        void Run()
        {
            TeamsNotificationContext context;
            try
            {
                context = resolveContext(notification);
            }
            catch (Exception ex)
            {
                LogError(log, $"resolve context pane={notification.PaneId ?? "-"}", ex);
                context = new TeamsNotificationContext
                {
                    IsAppActive = IsAnyWindowActive(),
                    IsAgent = TeamsNotificationService.LooksLikeAgentNotification(notification),
                };
            }

            try
            {
                service.Enqueue(notification, context);
            }
            catch (Exception ex)
            {
                LogError(log, $"enqueue pane={notification.PaneId ?? "-"}", ex);
            }
        }

        if (dispatcher.CheckAccess())
            Run();
        else
            dispatcher.BeginInvoke(Run);
    }

    public static bool IsAnyWindowActive()
    {
        try { return Application.Current?.Windows.OfType<Window>().Any(w => w.IsActive) == true; }
        catch { return false; }
    }
}
