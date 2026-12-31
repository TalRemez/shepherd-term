using System.Diagnostics;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Avalonia.Services;

/// <summary>
/// Startup milestones (ms since process start) in <c>&lt;home&gt;\logs\startup-avalonia.log</c>,
/// so startup regressions show up without a profiler. Cheap: a handful of lines per launch.
/// </summary>
public static class StartupLog
{
    private static readonly DateTime ProcessStart = Process.GetCurrentProcess().StartTime;
    private static readonly List<string> Lines = [];
    private static bool _flushed;

    public static double SinceStartMs => (DateTime.Now - ProcessStart).TotalMilliseconds;

    public static void Mark(string what)
    {
        lock (Lines)
            Lines.Add($"{SinceStartMs,8:F0} ms  {what}");
    }

    /// <summary>Writes the collected marks once (after the first prompt or a timeout).</summary>
    public static void Flush()
    {
        lock (Lines)
        {
            if (_flushed) return;
            _flushed = true;
            try
            {
                var path = ShepherdPaths.Combine("logs", "startup-avalonia.log");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllLines(path, [$"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} pid {Environment.ProcessId}", .. Lines]);
            }
            catch { }
        }
    }
}
