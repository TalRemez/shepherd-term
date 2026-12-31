using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ShepherdTerm.Core.Services.Resume;

/// <summary>One process in a process-table snapshot.</summary>
public sealed record ProcessEntry(int ProcessId, int ParentProcessId, string Name);

/// <summary>
/// The process table and command lines: Toolhelp + WMI on Windows (<see cref="WindowsProcessTreeProvider"/>),
/// <c>/proc</c> on Linux (<see cref="LinuxProcessTreeProvider"/>), <c>ps</c> on macOS
/// (<see cref="MacProcessTreeProvider"/>); a fake in tests. <see cref="ProcessTreeProviders.Default"/> picks one.
/// </summary>
public interface IProcessTreeProvider
{
    IReadOnlyList<ProcessEntry> GetProcesses();

    /// <summary>The process's command line, or null when it can't be read.</summary>
    string? GetCommandLine(int processId);
}

/// <summary>
/// Process table via <c>CreateToolhelp32Snapshot</c> (cheap: no WMI), command lines via WMI
/// <c>Win32_Process</c>, queried only for agent candidates and cached per process id (agents run
/// for hours; the cache drops pids that left the table).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessTreeProvider : IProcessTreeProvider
{
    private readonly ConcurrentDictionary<int, (string Name, string? CommandLine)> _commandLines = new();

    public IReadOnlyList<ProcessEntry> GetProcesses()
    {
        var result = new List<ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapprocess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            return result;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry))
                return result;
            do
            {
                result.Add(new ProcessEntry((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? ""));
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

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
            return cached.CommandLine;

        string? commandLine = null;
        string name = "";
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                $"SELECT Name, CommandLine FROM Win32_Process WHERE ProcessId = {processId}");
            foreach (var obj in searcher.Get())
            {
                name = obj["Name"]?.ToString() ?? "";
                commandLine = obj["CommandLine"]?.ToString();
            }
        }
        catch
        {
            // WMI unavailable / access denied: treat as unknown.
        }
        _commandLines[processId] = (name, commandLine);
        return commandLine;
    }

    private const uint Th32csSnapprocess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>What runs under a pane's shell right now.</summary>
public enum PaneProcessState
{
    /// <summary>The shell isn't in the process table (or no pid): nothing can be said.</summary>
    Unknown,
    /// <summary>The shell has no child processes: it sits at its prompt.</summary>
    Idle,
    /// <summary>Claude Code or Codex runs under the shell.</summary>
    Agent,
    /// <summary>Something else runs under the shell.</summary>
    Other,
}

public sealed record AgentDetection(PaneProcessState State, AgentLaunch? Launch = null);

/// <summary>Finds Claude Code / Codex among a shell's descendants.</summary>
public static class AgentProcessDetector
{
    private const int MaxDepth = 4;

    // Processes whose command line is worth reading: the agents themselves and script hosts that
    // run their npm packages. Everything else is skipped (one WMI query per candidate, cached).
    private static readonly string[] CandidateNames = ["claude", "codex", "node", "bun", "deno"];

    // Console hosts belong to whoever created the console, not to the user's command.
    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost.exe", "openconsole.exe",
    };

    public static AgentDetection Detect(int shellPid, IReadOnlyList<ProcessEntry> processes, Func<int, string?> commandLine)
    {
        if (shellPid <= 0 || !processes.Any(p => p.ProcessId == shellPid))
            return new AgentDetection(PaneProcessState.Unknown);

        var children = processes
            .Where(p => p.ProcessId != p.ParentProcessId && !IgnoredNames.Contains(p.Name))
            .ToLookup(p => p.ParentProcessId);

        if (!children[shellPid].Any())
            return new AgentDetection(PaneProcessState.Idle);

        // Breadth first: the outermost agent process carries the user's flags.
        var level = children[shellPid].ToList();
        var seen = new HashSet<int> { shellPid };
        for (int depth = 0; depth < MaxDepth && level.Count > 0; depth++)
        {
            var next = new List<ProcessEntry>();
            foreach (var p in level)
            {
                if (!seen.Add(p.ProcessId))
                    continue;
                if (IsCandidate(p.Name))
                {
                    var launch = AgentCommandLine.Parse(commandLine(p.ProcessId));
                    if (launch != null)
                        return new AgentDetection(PaneProcessState.Agent, launch);
                }
                next.AddRange(children[p.ProcessId]);
            }
            level = next;
        }

        return new AgentDetection(PaneProcessState.Other);
    }

    private static bool IsCandidate(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".exe", StringComparison.Ordinal))
            lower = lower[..^4];
        return CandidateNames.Any(c => lower == c || lower.StartsWith(c + "-", StringComparison.Ordinal));
    }
}
