using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using ShepherdTerm.Core.Services.Resume;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Scans for TCP ports being listened on by child processes of a terminal pane.
/// Used to show listening ports in the sidebar (like Shepherd Term's PortScanner.swift).
/// </summary>
public static class PortScanner
{
    /// <summary>
    /// Gets all TCP ports in LISTEN state for a given process and its children.
    /// </summary>
    public static List<int> GetListeningPorts(int processId)
    {
        var ports = new HashSet<int>();
        var processIds = GetProcessTree(processId);

        try
        {
            var properties = IPGlobalProperties.GetIPGlobalProperties();
            var listeners = properties.GetActiveTcpListeners();

            // netstat approach: match ports to PIDs via PowerShell
            // This is faster than iterating all connections
            var pidPorts = GetPidPortMap();

            foreach (var (pid, port) in pidPorts)
            {
                if (processIds.Contains(pid) && port > 0)
                    ports.Add(port);
            }
        }
        catch
        {
            // Port scanning is best-effort
        }

        return ports.OrderBy(p => p).ToList();
    }

    /// <summary>
    /// Gets all process IDs in the process tree (parent + all descendants).
    /// </summary>
    private static HashSet<int> GetProcessTree(int rootPid)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                return Descendants(rootPid, ProcessTreeProviders.Default.GetProcesses().Select(p => (p.ProcessId, p.ParentProcessId)));
            }
            catch
            {
                return [rootPid];
            }
        }
        return GetProcessTreeWmi(rootPid);
    }

    /// <summary><paramref name="rootPid"/> and all its descendants in a (pid, parent pid) table.</summary>
    public static HashSet<int> Descendants(int rootPid, IEnumerable<(int Pid, int ParentPid)> table)
    {
        var tree = new HashSet<int> { rootPid };
        var parentMap = table.Where(t => t.Pid != t.ParentPid).ToLookup(t => t.ParentPid, t => t.Pid);
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            foreach (var child in parentMap[queue.Dequeue()])
            {
                if (tree.Add(child))
                    queue.Enqueue(child);
            }
        }
        return tree;
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<int> GetProcessTreeWmi(int rootPid)
    {
        var tree = new HashSet<int> { rootPid };
        try
        {
            // Build parent->children map using WMI
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId, ParentProcessId FROM Win32_Process");
            var parentMap = new Dictionary<int, List<int>>();
            foreach (var obj in searcher.Get())
            {
                int pid = Convert.ToInt32(obj["ProcessId"]);
                int ppid = Convert.ToInt32(obj["ParentProcessId"]);
                if (!parentMap.ContainsKey(ppid))
                    parentMap[ppid] = [];
                parentMap[ppid].Add(pid);
            }
            // BFS to find all descendants
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                if (parentMap.TryGetValue(current, out var children))
                {
                    foreach (var child in children)
                    {
                        if (tree.Add(child))
                            queue.Enqueue(child);
                    }
                }
            }
        }
        catch
        {
            // Best effort — WMI may not be available
        }
        return tree;
    }

    /// <summary>
    /// Gets a mapping of PID to listening TCP ports using netstat.
    /// </summary>
    private static List<(int pid, int port)> GetPidPortMap()
    {
        if (!OperatingSystem.IsWindows())
            return GetPidPortMapLsof();

        var results = new List<(int pid, int port)>();

        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano -p TCP")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process == null) return results;

            while (!process.StandardOutput.EndOfStream)
            {
                var line = process.StandardOutput.ReadLine();
                if (line == null) continue;

                // Parse lines like: TCP    0.0.0.0:3000    0.0.0.0:0    LISTENING    12345
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5 &&
                    parts[0] == "TCP" &&
                    parts[3] == "LISTENING" &&
                    int.TryParse(parts[4], out int pid))
                {
                    var localAddr = parts[1];
                    int colonIndex = localAddr.LastIndexOf(':');
                    if (colonIndex >= 0 && int.TryParse(localAddr[(colonIndex + 1)..], out int port))
                    {
                        results.Add((pid, port));
                    }
                }
            }

            process.WaitForExit(3000);
        }
        catch
        {
            // Best effort
        }

        return results;
    }

    /// <summary>macOS/Linux: <c>lsof -nP -iTCP -sTCP:LISTEN -F pn</c> (no netstat with pids there).</summary>
    private static List<(int pid, int port)> GetPidPortMapLsof()
    {
        try
        {
            var psi = new ProcessStartInfo("lsof")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in (string[])["-nP", "-iTCP", "-sTCP:LISTEN", "-F", "pn"])
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process == null)
                return [];
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return ParseLsofListeners(output);
        }
        catch
        {
            return []; // lsof missing / not allowed: best effort
        }
    }

    /// <summary>
    /// Parses <c>lsof -F pn</c> output: a <c>p&lt;pid&gt;</c> line starts a process, each following
    /// <c>n&lt;addr&gt;:&lt;port&gt;</c> line is one listening socket (<c>n*:3000</c>, <c>n[::1]:5173</c>).
    /// </summary>
    public static List<(int pid, int port)> ParseLsofListeners(string output)
    {
        var results = new List<(int pid, int port)>();
        int pid = -1;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 2)
                continue;
            if (line[0] == 'p')
            {
                pid = int.TryParse(line.AsSpan(1), out var p) ? p : -1;
            }
            else if (line[0] == 'n' && pid > 0)
            {
                var colon = line.LastIndexOf(':');
                if (colon > 0 && int.TryParse(line.AsSpan(colon + 1), out var port) && port > 0)
                    results.Add((pid, port));
            }
        }
        return results;
    }
}
