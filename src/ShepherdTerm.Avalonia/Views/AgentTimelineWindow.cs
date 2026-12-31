using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ShepherdTerm.Avalonia.Controls;
using ShepherdTerm.Core.Services;

namespace ShepherdTerm.Avalonia.Views;

/// <summary>
/// One pane's agent timeline (port of the WPF window): newest first, an icon per event type (never
/// color only), a type filter and "Copy as text". Updates live from
/// <see cref="AgentTimelineRecorder.Recorded"/> (coalesced on the dispatcher). Code-only.
/// </summary>
public sealed class AgentTimelineWindow : Window
{
    /// <summary>Filter choices: label → event kinds (null = all).</summary>
    public static readonly IReadOnlyList<(string Label, AgentTimelineEventKind[]? Kinds)> Filters =
    [
        ("All events", null),
        ("Status changes", [AgentTimelineEventKind.StateChanged]),
        ("Notifications & questions", [AgentTimelineEventKind.Notification, AgentTimelineEventKind.Question, AgentTimelineEventKind.TeamsQuestion]),
        ("Answers", [AgentTimelineEventKind.Answer]),
        ("Follow-ups", [AgentTimelineEventKind.FollowUp]),
        ("Sessions & resume", [AgentTimelineEventKind.SessionStart, AgentTimelineEventKind.SessionEnd, AgentTimelineEventKind.ResumePrepared]),
    ];

    private readonly AgentTimelineRecorder _recorder;
    private readonly ComboBox _filter = new() { Width = 220, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private int _reloadQueued;

    public AgentTimelineWindow(AgentTimelineRecorder recorder, string paneId, string paneLabel)
    {
        _recorder = recorder;
        PaneId = paneId;
        Title = $"Agent timeline — {paneLabel}";
        Width = 640;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = SplitPaneHost.Brush("BackgroundBrush", Color.FromRgb(0x12, 0x12, 0x18));
        Foreground = SplitPaneHost.Brush("ForegroundBrush", Color.FromRgb(0xE4, 0xE4, 0xEF));
        _count.Foreground = SplitPaneHost.Brush("ForegroundDimBrush", Color.FromRgb(0x9A, 0x9A, 0xB0));
        AutomationProperties.SetName(_list, "Timeline events, newest first");

        _filter.ItemsSource = Filters.Select(f => f.Label).ToList();
        _filter.SelectedIndex = 0;
        _filter.SelectionChanged += (_, _) => Reload();
        AutomationProperties.SetName(_filter, "Filter by event type");

        var copy = new Button { Content = "Copy as text", Padding = new Thickness(10, 3, 10, 3) };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(CopyText());
            }
            catch (Exception) { /* clipboard busy: the user can retry */ }
        };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 10, 8), Children = { _filter, copy, _count } };
        DockPanel.SetDock(bar, Dock.Top);

        var legend = new TextBlock
        {
            Margin = new Thickness(10, 0, 10, 6),
            FontSize = 11,
            Foreground = _count.Foreground,
            TextWrapping = TextWrapping.Wrap,
            Text = "! needs you  ⟳ working  ○ idle  ■ no agent  ✉ notification  ? question  ⇗ sent to Teams  ✓ answer  ⟲ follow-up  ↻ resume  ▶ session start  ◼ session end",
        };
        DockPanel.SetDock(legend, Dock.Top);

        Content = new DockPanel { Children = { bar, legend, _list } };

        _recorder.Recorded += OnRecorded;
        Closed += (_, _) => _recorder.Recorded -= OnRecorded;
        Reload();
    }

    public string PaneId { get; }

    /// <summary>Events currently shown (newest first, filtered).</summary>
    public IReadOnlyList<AgentTimelineEvent> Shown { get; private set; } = [];

    public int FilterIndex
    {
        get => _filter.SelectedIndex;
        set => _filter.SelectedIndex = value;
    }

    /// <summary>The rows shown (tests).</summary>
    internal IReadOnlyList<Control> RowElements => _list.Items.OfType<Control>().ToList();

    public string CopyText() => AgentTimelineRecorder.ToText(Shown);

    private void OnRecorded(AgentTimelineEvent e)
    {
        if (e.PaneId != PaneId || Interlocked.Exchange(ref _reloadQueued, 1) == 1)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _reloadQueued, 0);
            Reload();
        }, DispatcherPriority.Background);
    }

    private void Reload()
    {
        var kinds = Filters[Math.Clamp(_filter.SelectedIndex, 0, Filters.Count - 1)].Kinds;
        Shown = _recorder.Events(PaneId).Where(e => kinds == null || kinds.Contains(e.Kind)).ToList();
        _list.Items.Clear();
        foreach (var e in Shown)
        {
            var time = new TextBlock
            {
                Text = e.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Width = 64,
                Foreground = _count.Foreground,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            };
            var icon = new TextBlock { Text = e.Icon, Width = 22, TextAlignment = TextAlignment.Center };
            var text = new TextBlock { Text = e.Summary, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, e.Summary);
            var row = new DockPanel { Margin = new Thickness(2, 1, 2, 1), Children = { time, icon, text } };
            DockPanel.SetDock(time, Dock.Left);
            DockPanel.SetDock(icon, Dock.Left);
            AutomationProperties.SetName(row, $"{time.Text} {AgentTimelineText.KindLabel(e.Kind)}: {e.Summary}");
            _list.Items.Add(row);
        }
        _count.Text = Shown.Count == 1 ? "1 event" : $"{Shown.Count} events";
    }
}
