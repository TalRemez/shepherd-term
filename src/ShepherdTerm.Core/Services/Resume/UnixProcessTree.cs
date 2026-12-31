using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ShepherdTerm.Core.Services.Resume;

/// <summary>Picks the process-table provider of the OS this process runs on.</summary>
public static class ProcessTreeProviders
{
    private static readonly Lazy<IProcessTreeProvider> LazyDefault = new(Create);

    /// <summary>One shared provider (its command-line cache is per instance).</summary>
    public static IProcessTreeProvider Default => LazyDefault.Value;

    /// <summary>A new provider for this OS.</summary>
    public static IProcessTreeProvider Create() =>
        OperatingSystem.IsWindows() ? new WindowsProcessTreeProvider()
        : OperatingSystem.IsMacOS() ? new MacProcessTreeProvider()
        : new LinuxProcessTreeProvider();
}

/// <summary>
/// Linux: the process table from <c>/proc/&lt;pid&gt;/stat</c> (pid, comm, ppid), command lines from
/// <c>/proc/&lt;pid&gt;/cmdline</c> (NUL-separated argv). No external processes, no caching needed.
/// </summary>
public sealed class LinuxProcessTreeProvider(string procRoot = "/proc") : IProcessTreeProvider
{
    public IReadOnlyList<ProcessEntry> GetProcesses()
    {
        var result = new List<ProcessEntry>();
        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(procRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }
        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0 || !char.IsAsciiDigit(name[0]))
                continue;
            try
            {
                if (UnixProcessParsing.ParseProcStat(File.ReadAllText(Path.Combine(dir, "stat"))) is { } entry)
                    result.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The process exited while we listed /proc.
            }
        }
        return result;
    }

    public string? GetCommandLine(int processId)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(procRoot, processId.ToString(CultureInfo.InvariantCulture), "cmdline"));
            return UnixProcessParsing.CommandLineFromProcCmdline(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// macOS: no <c>/proc</c>; the process table comes from <c>ps -axo pid=,ppid=,comm=</c>, a command
/// line from <c>ps -ww -o args= -p &lt;pid&gt;</c> (queried only for agent candidates and cached per pid,
/// like the WMI lookups on Windows). <c>ps</c> is always present on macOS; any failure = empty/unknown.
/// </summary>
public sealed class MacProcessTreeProvider : IProcessTreeProvider
{
    private readonly ConcurrentDictionary<int, string?> _commandLines = new();

    public IReadOnlyList<ProcessEntry> GetProcesses()
    {
        var output = RunPs(["-axo", "pid=,ppid=,comm="]);
        var result = output == null ? [] : UnixProcessParsing.ParsePsTable(output);
        var alive = result.Select(p => p.ProcessId).ToHashSet();
        foreach (var pid in _commandLines.Keys)
        {
            if (!alive.Contains(pid))
                _commandLines.TryRemove(pid, out _);
        }
        return result;
    }

    public string? GetCommandLine(int processId)
    {
        if (_commandLines.TryGetValue(processId, out var cached))
            return cached;
        var output = RunPs(["-ww", "-o", "args=", "-p", processId.ToString(CultureInfo.InvariantCulture)]);
        var commandLine = string.IsNullOrWhiteSpace(output) ? null : output.Trim();
        _commandLines[processId] = commandLine;
        return commandLine;
    }

    private static string? RunPs(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/ps")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process == null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return output;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}

/// <summary>Pure parsing of <c>/proc</c> and <c>ps</c> output (tested with captured samples on every OS).</summary>
public static class UnixProcessParsing
{
    /// <summary>
    /// One <c>/proc/&lt;pid&gt;/stat</c> line: <c>pid (comm) state ppid …</c>. comm may contain spaces and
    /// parentheses, so it runs to the <b>last</b> ')'. Null when malformed.
    /// </summary>
    public static ProcessEntry? ParseProcStat(string stat)
    {
        var open = stat.IndexOf('(', StringComparison.Ordinal);
        var close = stat.LastIndexOf(')');
        if (open <= 0 || close < open)
            return null;
        if (!int.TryParse(stat.AsSpan(0, open).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            return null;
        var comm = stat[(open + 1)..close];
        var rest = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // rest[0] = state, rest[1] = ppid
        if (rest.Length < 2 || !int.TryParse(rest[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid))
            return null;
        return new ProcessEntry(pid, ppid, comm);
    }

    /// <summary>
    /// <c>ps -axo pid=,ppid=,comm=</c>: "  pid  ppid command" per line. comm is the executable path on
    /// macOS (it may contain spaces); the entry's name is its file name (a login shell shows as <c>-zsh</c>).
    /// </summary>
    public static List<ProcessEntry> ParsePsTable(string output)
    {
        var result = new List<ProcessEntry>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            var first = line.IndexOf(' ', StringComparison.Ordinal);
            if (first <= 0 || !int.TryParse(line.AsSpan(0, first), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                continue;
            var afterPid = line[first..].TrimStart();
            var second = afterPid.IndexOf(' ', StringComparison.Ordinal);
            var ppidText = second < 0 ? afterPid : afterPid[..second];
            if (!int.TryParse(ppidText, NumberStyles.None, CultureInfo.InvariantCulture, out var ppid))
                continue;
            var comm = second < 0 ? "" : afterPid[second..].Trim();
            result.Add(new ProcessEntry(pid, ppid, FileName(comm)));
        }
        return result;
    }

    private static string FileName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash >= 0 && slash < path.Length - 1 ? path[(slash + 1)..] : path;
    }

    /// <summary>
    /// <c>/proc/&lt;pid&gt;/cmdline</c> (argv, each NUL-terminated) as one command line in the quoting
    /// <see cref="AgentCommandLine"/> tokenizes (Windows rules), so every argument survives as one token.
    /// Null when empty (kernel threads, zombies).
    /// </summary>
    public static string? CommandLineFromProcCmdline(byte[] cmdline)
    {
        var text = Encoding.UTF8.GetString(cmdline);
        var args = text.Split('\0');
        var count = args.Length;
        while (count > 0 && args[count - 1].Length == 0)
            count--;
        if (count == 0)
            return null;
        return JoinArguments(args.Take(count));
    }

    /// <summary>Joins arguments with CommandLineToArgvW-compatible quoting.</summary>
    public static string JoinArguments(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            AppendQuoted(sb, arg);
        }
        return sb.ToString();
    }

    private static void AppendQuoted(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(arg);
            return;
        }
        sb.Append('"');
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Backslashes are literal unless they precede a quote: then double them and escape the quote.
            sb.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }
}
