using System.Runtime.InteropServices;
using ShepherdTerm.Core.Services.Resume;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Child processes of a shell: a Toolhelp snapshot on Windows (cheap, no WMI), the process table of
/// <see cref="ProcessTreeProviders.Default"/> on macOS/Linux.
/// </summary>
public static class ShellChildProcesses
{
    /// <summary>
    /// Helpers that don't mean "a program is running in the shell": <c>sterm</c> itself (a script
    /// notifying from inside the shell), ConPTY hosts, and prompt renderers.
    /// </summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "sterm.exe", "conhost.exe", "OpenConsole.exe", "oh-my-posh.exe",
        // macOS/Linux names of the same helpers.
        "sterm", "oh-my-posh",
    };

    /// <summary>
    /// Direct child process names (minus <see cref="Ignored"/> helpers) of each of
    /// <paramref name="shellPids"/>, from one snapshot (status colors poll every pane at once).
    /// Shells that are not found map to an empty list; null on failure.
    /// </summary>
    public static Dictionary<int, List<string>>? ChildNames(IReadOnlyCollection<int> shellPids)
    {
        var result = new Dictionary<int, List<string>>();
        foreach (var pid in shellPids)
        {
            if (pid > 0)
                result[pid] = [];
        }
        if (result.Count == 0)
            return result;
        if (!OperatingSystem.IsWindows())
        {
            var table = ProcessTable();
            return table == null ? null : ChildNamesFrom(table, result.Keys);
        }
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandle)
            return null;
        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry))
                return null;
            do
            {
                if (result.TryGetValue((int)entry.th32ParentProcessID, out var names)
                    && entry.th32ProcessID != entry.th32ParentProcessID
                    && !Ignored.Contains(entry.szExeFile))
                    names.Add(entry.szExeFile);
            }
            while (Process32NextW(snapshot, ref entry));
            return result;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>
    /// Direct children (names, minus <see cref="Ignored"/> helpers) of each of <paramref name="shellPids"/>
    /// in a process table. Pure; shells without children (or not in the table) map to an empty list.
    /// </summary>
    public static Dictionary<int, List<string>> ChildNamesFrom(IReadOnlyList<ProcessEntry> table, IEnumerable<int> shellPids)
    {
        var result = new Dictionary<int, List<string>>();
        foreach (var pid in shellPids)
        {
            if (pid > 0)
                result[pid] = [];
        }
        foreach (var p in table)
        {
            if (result.TryGetValue(p.ParentProcessId, out var names) && p.ProcessId != p.ParentProcessId && !Ignored.Contains(p.Name))
                names.Add(p.Name);
        }
        return result;
    }

    private static IReadOnlyList<ProcessEntry>? ProcessTable()
    {
        try
        {
            var table = ProcessTreeProviders.Default.GetProcesses();
            return table.Count == 0 ? null : table;
        }
        catch
        {
            return null;
        }
    }

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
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
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
