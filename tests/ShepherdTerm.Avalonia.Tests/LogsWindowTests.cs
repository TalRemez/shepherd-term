using Avalonia.Headless.XUnit;
using FluentAssertions;
using ShepherdTerm.Avalonia.Views;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>Command logs window: sorting by a clicked column header (temp logs folder only).</summary>
public sealed class LogsWindowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sterm-logs-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static LogsWindow.Row Row(string command, int minutesAgo, int? exit, double? seconds, string workspace = "ws") =>
        new(new CommandLogEntry
        {
            Command = command,
            StartedAt = DateTime.UtcNow.AddMinutes(-minutesAgo),
            CompletedAt = seconds is { } s ? DateTime.UtcNow.AddMinutes(-minutesAgo).AddSeconds(s) : null,
            ExitCode = exit,
        }, workspace, "tab", "pane");

    private static readonly LogsWindow.Row[] Sample =
    [
        Row("make", 3, 2, 5),
        Row("ls", 1, 0, 0.2),
        Row("sleep 100", 2, null, null), // still running
        Row("git status", 4, 0, 1),
    ];

    private static string[] Commands(IEnumerable<LogsWindow.Row> rows) => rows.Select(r => r.Command).ToArray();

    [Fact]
    public void Sort_ByTime_NewestFirstByDefault()
    {
        Commands(LogsWindow.Sort(Sample, LogsWindow.TimeColumn, descending: true)).Should().Equal("ls", "sleep 100", "make", "git status");
        Commands(LogsWindow.Sort(Sample, LogsWindow.TimeColumn, descending: false)).Should().Equal("git status", "make", "sleep 100", "ls");
    }

    [Fact]
    public void Sort_ByCommand_IsAlphabetical()
    {
        Commands(LogsWindow.Sort(Sample, 4, descending: false)).Should().Equal("git status", "ls", "make", "sleep 100");
        Commands(LogsWindow.Sort(Sample, 4, descending: true)).Should().Equal("sleep 100", "make", "ls", "git status");
    }

    [Fact]
    public void Sort_ByExitAndDuration_IsNumeric_RunningLast()
    {
        Commands(LogsWindow.Sort(Sample, 6, descending: true)).Should().Equal("make", "ls", "git status", "sleep 100");
        Commands(LogsWindow.Sort(Sample, 7, descending: false)).Should().Equal("ls", "git status", "make", "sleep 100");
        Commands(LogsWindow.Sort(Sample, 7, descending: true)).Should().Equal("make", "git status", "ls", "sleep 100");
    }

    [AvaloniaFact]
    public void ClickingAHeader_SortsTheList_AndMarksTheColumn()
    {
        var log = new CommandLogService(_dir);
        log.RecordManualCommandSubmission("pane-1", "ws-1", "tab-1", "zebra", null);
        log.RecordManualCommandSubmission("pane-1", "ws-1", "tab-1", "alpha", null);
        var window = new LogsWindow(log, null, null, null);
        Commands(window.Rows).Should().Equal("alpha", "zebra"); // newest first
        window.HeaderLabel(LogsWindow.TimeColumn).Should().Be("Time ▼");

        window.SortBy(4);
        Commands(window.Rows).Should().Equal("alpha", "zebra");
        window.HeaderLabel(4).Should().Be("Command ▲", "the sort direction is a glyph, not only a color");
        window.HeaderLabel(LogsWindow.TimeColumn).Should().Be("Time");

        window.SortBy(4);
        Commands(window.Rows).Should().Equal("zebra", "alpha");
        window.HeaderLabel(4).Should().Be("Command ▼");
    }
}
