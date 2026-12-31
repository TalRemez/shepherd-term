// End-to-end "keystroke → pixels on screen" latency of a Shepherd Term build (WPF ShepherdTerm.exe or
// Avalonia ShepherdTermX.exe), measured the same way for both:
//
//   dotnet run --project bench/perf/screen-latency -c Release -- --app <dir>\ShepherdTerm.exe [--samples 40]
//
// It starts the app as a SEPARATE instance (--instance e2e --home %TEMP%\sterm-e2e-home, its own
// daemon), with cmd.exe (no profile) and a steady cursor, waits for the prompt, then types "x" through
// the instance's own pipe (PANE.SEND: sanitized text, the same path as `sterm send`; never window
// input) and watches the app window's pixels with Windows.Graphics.Capture (the window's own content,
// also when other windows cover it; --dd = DXGI Desktop Duplication of the screen instead). Latency =
// from just before the pipe request to the QPC time of the first captured frame whose pixels changed:
// pipe hop + daemon + shell echo + parse + the app's render pipeline + DWM composition. It stops only
// the processes it started (app PID + the instance's daemon from the same folder).
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

const string Instance = "e2e";
string? appPath = null;
int samples = 40;
bool useDesktopDuplication = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--dd") useDesktopDuplication = true;
    if (args[i] == "--app") appPath = args[++i];
    else if (args[i] == "--samples") samples = int.Parse(args[++i]);
}
if (appPath == null || !File.Exists(appPath))
{
    Console.Error.WriteLine("usage: --app <path to ShepherdTerm.exe or ShepherdTermX.exe> [--samples N]");
    return 2;
}
string pipePath = $@"\\.\pipe\sterm-{Instance}";
if (File.Exists(pipePath))
{
    Console.Error.WriteLine($"{pipePath} exists: another e2e instance is running");
    return 2;
}

var home = Path.Combine(Path.GetTempPath(), "sterm-e2e-home");
if (Directory.Exists(home)) Directory.Delete(home, true);
Directory.CreateDirectory(home);
File.WriteAllText(Path.Combine(home, "settings.json"), JsonSerializer.Serialize(new Dictionary<string, object>
{
    ["teamsNotificationsEnabled"] = false, ["teamsMessageCardEnabled"] = false, ["agentChatVisibleOnStartup"] = false,
    ["restoreSessionOnStartup"] = false, ["confirmOnClose"] = false, ["checkForUpdatesAutomatically"] = false,
    ["defaultShell"] = "cmd.exe /Q /K prompt $G", ["cursorBlink"] = false, ["cursorStyle"] = "block",
    ["attentionPlaySound"] = false, ["agentStatusPopWindow"] = false,
}));

var app = Process.Start(new ProcessStartInfo(appPath) { ArgumentList = { "--instance", Instance, "--home", home }, UseShellExecute = false })!;
try
{
    Wait(() => File.Exists(pipePath), 30000, "app pipe");
    // The pipe can be up before the app registered its handler: retry until STATUS names a pid.
    int pid = 0;
    Wait(() => Query("STATUS").TryGetProperty("pid", out var p) && (pid = p.GetInt32()) > 0, 30000, "STATUS");
    if (pid != app.Id)
        throw new Exception("pipe answered by another process");
    string pane = "";
    Wait(() =>
    {
        var panes = Query("PANE.LIST");
        if (panes.TryGetProperty("panes", out var list) && list.GetArrayLength() > 0)
            pane = list[0].GetProperty("id").GetString()!;
        return pane.Length > 0;
    }, 30000, "a pane");
    Wait(() => PaneText(pane).Contains('>'), 30000, "the prompt");
    Thread.Sleep(1500);

    app.Refresh();
    Wait(() => { app.Refresh(); return app.MainWindowHandle != 0; }, 10000, "main window");
    // The largest visible top-level window of the process (MainWindowHandle can be a helper window).
    var hwnd = Native.LargestVisibleWindow(app.Id) ?? app.MainWindowHandle;
    // Make sure nothing covers it (no input is sent to it).
    Native.ShowWindow(hwnd, 9 /* SW_RESTORE */);
    Native.SetWindowPos(hwnd, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
    Thread.Sleep(500);
    Native.DwmGetWindowAttribute(hwnd, 9 /* EXTENDED_FRAME_BOUNDS */, out var rect, Marshal.SizeOf<Native.RECT>());

    Console.WriteLine($"window {hwnd} rect {rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}");
    using ICapture capture = useDesktopDuplication ? new DesktopCapture(rect) : new WindowCapture(hwnd);
    capture.Start();
    Thread.Sleep(1000);

    // The window must really be on screen (not covered by another window), or we'd be measuring
    // someone else's pixels: one typed character has to change the captured region.
    capture.WaitForQuiet(300, 3000);
    var before = capture.LatestHash;
    long probeT0 = Stopwatch.GetTimestamp();
    Query("PANE.SEND", new() { ["paneId"] = pane, ["text"] = "x" });
    if (capture.WaitForChange(before, probeT0, 2000) == null)
    {
        Console.WriteLine($"[screen latency {Path.GetFileName(appPath)}] ABORTED: the app window is not visible on screen (covered?); nothing measured");
        return 3;
    }

    var latencies = new List<double>();
    for (int i = 0; i < samples; i++)
    {
        if (i > 0 && i % 25 == 0)
        {
            // Keep the input line short: Enter runs "xxxx…" (an unknown command) and cmd prints a new prompt.
            Query("PANE.SEND", new() { ["paneId"] = pane, ["enter"] = "true" });
            Thread.Sleep(800);
        }
        Thread.Sleep(100);
        // Trailing frames of the previous echo (cursor moves) must not count: wait for 200 ms of no change.
        capture.WaitForQuiet(200, 2000);
        var baseline = capture.LatestHash;
        long t0 = Stopwatch.GetTimestamp();
        Query("PANE.SEND", new() { ["paneId"] = pane, ["text"] = "x" });
        var frame = capture.WaitForChange(baseline, t0, 1000);
        latencies.Add(frame is { } f ? Stopwatch.GetElapsedTime(t0, f).TotalMilliseconds : double.NaN);
        // STERM_E2E_TRACE=<file>: raw QPC "sent screen" per sample (pairs with the app's STERM_FRAME_TRACE).
        if (Environment.GetEnvironmentVariable("STERM_E2E_TRACE") is { } trace && frame is { } shown)
            File.AppendAllText(trace, $"{t0} {shown}{Environment.NewLine}");
    }
    Native.SetWindowPos(hwnd, -2 /* HWND_NOTOPMOST */, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
    Console.WriteLine($"desktop frames seen {capture.FrameCount}, window changes {capture.ChangeCount}");
    Console.WriteLine("pane tail: " + PaneText(pane).Replace('\n', '|').Trim());

    var ok = latencies.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
    var line = ok.Count == 0
        ? $"[screen latency {Path.GetFileName(appPath)}] no frames detected"
        : $"[screen latency {Path.GetFileName(appPath)} {Environment.GetEnvironmentVariable("STERM_AVALONIA_COMPOSITION")}] key (pipe) → echo on screen: median {ok[ok.Count / 2]:F1} ms  p90 {ok[(int)(ok.Count * 0.9)]:F1} ms  min {ok[0]:F1} ms  max {ok[^1]:F1} ms  ({ok.Count}/{samples} detected)";
    Console.WriteLine(line);
    Console.WriteLine("samples: " + string.Join(" ", ok.Select(x => x.ToString("F1"))));
    var results = Path.Combine(Path.GetTempPath(), "sterm-perf", "results.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(results)!);
    File.AppendAllText(results, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    return 0;
}
finally
{
    if (!app.HasExited) app.Kill();
    // The instance's daemon, only if it runs from the same folder as the app we started.
    var daemonExe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(appPath))!, "sterm-daemon.exe");
    foreach (var p in Process.GetProcessesByName("sterm-daemon"))
    {
        try
        {
            if (string.Equals(p.MainModule?.FileName, daemonExe, StringComparison.OrdinalIgnoreCase) && CommandLineHasInstance(p.Id))
                p.Kill();
        }
        catch { }
    }
}

static bool CommandLineHasInstance(int pid)
{
    var psi = new ProcessStartInfo("powershell", $"-NoProfile -Command \"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine\"")
    { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    using var ps = Process.Start(psi)!;
    var cmd = ps.StandardOutput.ReadToEnd();
    ps.WaitForExit();
    return System.Text.RegularExpressions.Regex.IsMatch(cmd, @"--instance\s+" + Instance + @"(\s|$)");
}

static string PaneText(string pane)
{
    var r = Query("PANE.TEXT", new() { ["paneId"] = pane, ["last"] = "5" });
    return r.TryGetProperty("lines", out var lines) ? string.Join("\n", lines.EnumerateArray().Select(l => l.GetString())) : "";
}

static JsonElement Query(string command, Dictionary<string, string>? args = null)
{
    using var pipe = new NamedPipeClientStream(".", $"sterm-{Instance}", PipeDirection.InOut);
    pipe.Connect(5000);
    var line = JsonSerializer.Serialize(new { command, args = args ?? [] }) + "\n";
    var bytes = Encoding.UTF8.GetBytes(line);
    pipe.Write(bytes);
    pipe.Flush();
    using var reader = new StreamReader(pipe, Encoding.UTF8);
    var reply = reader.ReadLine() ?? "{}";
    using var doc = JsonDocument.Parse(reply);
    var root = doc.RootElement.Clone();
    // Some replies wrap the JSON in a string.
    return root.ValueKind == JsonValueKind.String ? JsonDocument.Parse(root.GetString()!).RootElement.Clone() : root;
}

static void Wait(Func<bool> cond, int timeoutMs, string what)
{
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        try { if (cond()) return; } catch { }
        Thread.Sleep(50);
    }
    throw new TimeoutException("timed out waiting for " + what);
}

public static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(nint hwnd, int cmd);

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);

    public static nint? LargestVisibleWindow(int processId)
    {
        nint best = 0;
        long bestArea = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == processId && IsWindowVisible(h) && GetWindowRect(h, out var r))
            {
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; best = h; }
            }
            return true;
        }, 0);
        return best == 0 ? null : best;
    }

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
