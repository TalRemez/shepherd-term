using System.Runtime.InteropServices;

namespace ShepherdTerm.Core.Services;

/// <summary>Child processes of a shell (Toolhelp snapshot; cheap, no WMI).</summary>
public static class ShellChildProcesses
{
    /// <summary>
    /// Helpers that don't mean "a program is running in the shell": <c>sterm</c> itself (a script
    /// notifying from inside the shell), ConPTY hosts, and prompt renderers.
    /// </summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "sterm.exe", "conhost.exe", "OpenConsole.exe", "oh-my-posh.exe",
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
