using System.Diagnostics;
using System.Text;
using Xunit.Abstractions;

namespace ShepherdTerm.Tests.Perf;

/// <summary>
/// Opt-in performance measurements (not assertions). Run with
/// <c>$env:STERM_PERF='1'; dotnet test tests/ShepherdTerm.Tests -c Release --filter "Category=Perf" --logger "console;verbosity=detailed"</c>.
/// Results are printed and appended to <c>%TEMP%\sterm-perf\results.txt</c> (or <c>STERM_PERF_OUT</c>).
/// </summary>
internal static class PerfHarness
{
    public static bool Enabled => Environment.GetEnvironmentVariable("STERM_PERF") == "1";

    public static void Report(ITestOutputHelper output, string line)
    {
        output.WriteLine(line);
        try
        {
            var path = Environment.GetEnvironmentVariable("STERM_PERF_OUT")
                       ?? Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Runs <paramref name="body"/> <paramref name="iterations"/> times after a warm-up; returns (median ms, allocated bytes per iteration).</summary>
    public static (double MedianMs, double MinMs, long AllocPerIter) Measure(Action body, int iterations = 5, int warmup = 1)
    {
        for (int i = 0; i < warmup; i++) body();
        var times = new List<double>(iterations);
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            body();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        long alloc = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / iterations;
        times.Sort();
        return (times[times.Count / 2], times[0], alloc);
    }

    /// <summary>Like PowerShell <c>1..n | % { "line $_ with some text" }</c> as ConPTY emits it (CRLF).</summary>
    public static byte[] PlainLines(int n)
    {
        var sb = new StringBuilder(n * 28);
        for (int i = 1; i <= n; i++)
            sb.Append("line ").Append(i).Append(" with some text\r\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Full-width coloured lines: every word a different SGR colour (ls --color / build logs).</summary>
    public static byte[] ColouredLines(int n, int cols = 120)
    {
        var sb = new StringBuilder(n * cols * 2);
        string[] words = ["error:", "warning", "src/Foo/Bar.cs(12,5):", "https://example.com/x", "OK", "12.5ms", "passed", "[INFO]"];
        for (int i = 0; i < n; i++)
        {
            int len = 0, w = 0;
            while (len < cols - 24)
            {
                var word = words[(i + w) % words.Length];
                sb.Append("\u001b[").Append(31 + (w % 7)).Append('m').Append(word).Append("\u001b[0m ");
                len += word.Length + 1;
                w++;
            }
            sb.Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static IEnumerable<ArraySegment<byte>> Chunks(byte[] data, int size)
    {
        for (int i = 0; i < data.Length; i += size)
            yield return new ArraySegment<byte>(data, i, Math.Min(size, data.Length - i));
    }

    public static string Mbps(long bytes, double ms) => $"{bytes / 1048576.0 / (ms / 1000.0):F1} MB/s";
}
