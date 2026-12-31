"""
End-to-end timings of the real app in a SEPARATE instance (never the user's):
  ShepherdTerm --instance perf --home %TEMP%\\sterm-perf-home  (+ its own sterm-daemon --instance perf)

  python bench/perf/app_perf.py [--bin <dir with ShepherdTerm.exe/sterm-daemon.exe>] [--panes 6] [--lines 50000]

Measures: startup to first prompt (cold = app starts the daemon, warm = daemon already running,
reattach with N restored panes, N restored panes with fresh shells) and output throughput inside a
pane (bench/perf/console-throughput.ps1, same script as for conhost / Windows Terminal).
Talks to the app only through its own pipe (\\\\.\\pipe\\sterm-perf); stops only processes whose
command line names this instance and whose exe is the one it launched.
"""
import argparse, json, os, shutil, subprocess, sys, tempfile, threading, time
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
INSTANCE = "perf"
PIPE_ROOT = "\\\\.\\pipe\\"
APP_PIPE, DAEMON_PIPE = f"sterm-{INSTANCE}", f"sterm-daemon-{INSTANCE}"
HOME = Path(tempfile.gettempdir()) / "sterm-perf-home"
RESULTS = Path(tempfile.gettempdir()) / "sterm-perf" / "results.txt"
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def log(msg):
    line = f"[{time.strftime('%H:%M:%S')}] {msg}"
    print(line, flush=True)
    RESULTS.parent.mkdir(parents=True, exist_ok=True)
    with open(RESULTS, "a", encoding="utf-8") as f:
        f.write(line + "\n")


def pipe_exists(name):
    return os.path.exists(PIPE_ROOT + name)


def find_bins(arg, app_name="ShepherdTerm.exe"):
    if arg:
        d = Path(arg)
        return d / app_name, d / "sterm-daemon.exe"
    app = sorted((REPO / "src" / "ShepherdTerm" / "bin" / "Release").glob("*/ShepherdTerm.exe"))
    daemon = sorted((REPO / "src" / "ShepherdTerm.Daemon" / "bin" / "Release").glob("*/sterm-daemon.exe"))
    if not app or not daemon:
        sys.exit("Build Release first: dotnet build ShepherdTerm.sln -c Release")
    return app[0], daemon[0]


def query(command, args=None, timeout=5.0):
    """One JSON request/reply on the perf instance's app pipe (same wire format as sterm.exe)."""
    result = {}

    def run():
        try:
            with open(PIPE_ROOT + APP_PIPE, "r+b", buffering=0) as p:
                p.write((json.dumps({"command": command, "args": args or {}}) + "\n").encode())
                data = b""
                while not data.endswith(b"\n"):
                    chunk = p.read(65536)
                    if not chunk:
                        break
                    data += chunk
            r = json.loads(data.decode("utf-8-sig") or "{}")
            result.update(r if isinstance(r, dict) else {"value": r})
        except Exception as e:
            result["exception"] = str(e)

    t = threading.Thread(target=run, daemon=True)
    t.start()
    t.join(timeout)
    return result


def our_processes(exe_names):
    """PIDs of processes started for THIS instance only (command line has --instance perf)."""
    ps = ("Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match '--instance\\s+%s(\\s|$)' -and "
          "($_.Name -in @(%s)) } | ForEach-Object { \"$($_.ProcessId)|$($_.ExecutablePath)\" }"
          % (INSTANCE, ",".join(f"'{n}'" for n in exe_names)))
    out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True,
                         creationflags=NO_WINDOW).stdout
    pids = []
    for line in out.splitlines():
        if "|" in line:
            pid, path = line.split("|", 1)
            pids.append((int(pid), path))
    return pids


class Instance:
    def __init__(self, app_exe, daemon_exe):
        self.app_exe, self.daemon_exe = app_exe, daemon_exe
        self.env = dict(os.environ)
        for k in list(self.env):
            if k.upper().startswith(("CMUX_", "STERM_")):
                self.env.pop(k)
        self.env.update({"STERM_INSTANCE": INSTANCE, "STERM_PIPE_TAG": INSTANCE, "STERM_HOME": str(HOME)})
        self.opts = ["--instance", INSTANCE, "--home", str(HOME)]
        self.app = None

    def start_daemon(self):
        p = subprocess.Popen([str(self.daemon_exe), *self.opts], env=self.env, creationflags=NO_WINDOW,
                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        wait(lambda: pipe_exists(DAEMON_PIPE), 15, "daemon pipe")
        return p

    def start_app(self):
        self.app = subprocess.Popen([str(self.app_exe), *self.opts], env=self.env,
                                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return self.app

    def kill_app(self):
        if self.app and self.app.poll() is None:
            # No /T: the daemon must survive (it is what keeps the shells alive across app restarts).
            subprocess.run(["taskkill", "/PID", str(self.app.pid), "/F"], capture_output=True, creationflags=NO_WINDOW)
            self.app.wait(10)
        wait(lambda: not pipe_exists(APP_PIPE), 10, "app pipe gone")

    def kill_all(self):
        self.kill_app() if self.app else None
        for pid, path in our_processes(["sterm-daemon.exe", self.app_exe.name]):
            if Path(path).resolve() in (self.daemon_exe.resolve(), self.app_exe.resolve()):
                subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], capture_output=True, creationflags=NO_WINDOW)
        wait(lambda: not pipe_exists(DAEMON_PIPE), 10, "daemon pipe gone")


def wait(cond, timeout, what, interval=0.05):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if cond():
            return True
        time.sleep(interval)
    raise RuntimeError(f"timed out: {what}")


def panes():
    return query("PANE.LIST").get("panes") or []


def at_prompt(pane_id):
    r = query("PANE.TEXT", {"paneId": pane_id, "last": "10"})
    # Narrow panes wrap "PS C:\Users\name>" over two rows: look at the joined tail.
    text = "".join(l or "" for l in r.get("lines") or [])
    return "PS " in text and text.rstrip().endswith(">")


def time_to_prompts(t0, expect_panes, timeout=60):
    wait(lambda: pipe_exists(APP_PIPE), timeout, "app pipe")
    t_pipe = time.monotonic() - t0
    wait(lambda: len(panes()) >= expect_panes, timeout, f"{expect_panes} panes", 0.05)
    ids = [p["id"] for p in panes()]
    ready = {}
    end = time.monotonic() + timeout
    while len(ready) < len(ids) and time.monotonic() < end:
        for i in ids:
            if i not in ready and at_prompt(i):
                ready[i] = time.monotonic() - t0
        time.sleep(0.03)
    first = min(ready.values()) if ready else float("nan")
    last = max(ready.values()) if len(ready) == len(ids) else float("nan")
    return t_pipe, first, last, len(ids)


def prepare_home(restore, agent_chat=False):
    if HOME.exists():
        if not (HOME / ".sterm-perf-home").exists():
            sys.exit(f"{HOME} exists and wasn't created by this script")
        shutil.rmtree(HOME)
    HOME.mkdir(parents=True)
    (HOME / ".sterm-perf-home").write_text("created by bench/perf/app_perf.py\n")
    (HOME / "settings.json").write_text(json.dumps({
        "teamsNotificationsEnabled": False, "teamsMessageCardEnabled": False,
        "agentChatVisibleOnStartup": agent_chat, "restoreSessionOnStartup": restore,
        "confirmOnClose": False, "checkForUpdatesAutomatically": False,
        "defaultShell": "powershell.exe -NoLogo -NoProfile", "attentionPlaySound": False,
        "agentStatusPopWindow": False,
    }, indent=2))


def cpu_profile(seconds, pids):
    """Per-process and top-thread CPU time (ms) over `seconds` for the given {name: pid}."""
    ps = r"""
$ids = @(%s)
function snap { $h=@{}; foreach ($p in Get-Process -Id $ids -ErrorAction SilentlyContinue) { $h["$($p.Id)"] = $p.TotalProcessorTime.TotalMilliseconds; foreach ($t in $p.Threads) { try { $h["$($p.Id)/$($t.Id)"] = $t.TotalProcessorTime.TotalMilliseconds } catch {} } }; $h }
$a = snap; Start-Sleep -Seconds %d; $b = snap
$b.Keys | ForEach-Object { "{0}={1:F0}" -f $_, ($b[$_] - ($a[$_] | ForEach-Object { $_ }) ) }
""" % (",".join(str(p) for p in pids.values()), seconds)
    out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True, creationflags=NO_WINDOW).stdout
    vals = {}
    for line in out.splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            try:
                vals[k.strip()] = float(v)
            except ValueError:
                pass
    names = {str(v): k for k, v in pids.items()}
    parts = []
    for pid, name in names.items():
        total = vals.get(pid, 0)
        threads = sorted(((v, k) for k, v in vals.items() if k.startswith(pid + "/")), reverse=True)[:3]
        parts.append(f"{name} {total / seconds / 10:.0f}% CPU (top threads: " +
                     ", ".join(f"{v / seconds / 10:.0f}%" for v, _ in threads) + ")")
    return "; ".join(parts)


def profile_type(inst, lines):
    """Runs `cmd /c type` of a big file in a pane: wall time to the next prompt + CPU per process/thread meanwhile."""
    out_dir = Path(tempfile.gettempdir()) / "sterm-perf"
    f = out_dir / f"lines-{lines}.txt"
    if not f.exists():
        f.write_bytes("".join(f"line {i} with some text\r\n" for i in range(1, lines + 1)).encode())
    pid = panes()[0]["id"]
    daemon = [p for p, path in our_processes(["sterm-daemon.exe"])]
    conhosts = subprocess.run(["powershell", "-NoProfile", "-Command",
                               f"Get-CimInstance Win32_Process -Filter \"ParentProcessId={daemon[0]} and Name='conhost.exe'\" | % ProcessId"],
                              capture_output=True, text=True, creationflags=NO_WINDOW).stdout.split()
    pids = {"app": inst.app.pid, "daemon": daemon[0]}
    for i, c in enumerate(conhosts):
        pids[f"conhost{i}"] = int(c)
    sample = {}
    t = threading.Thread(target=lambda: sample.setdefault("cpu", cpu_profile(6, pids)), daemon=True)
    t0 = time.monotonic()
    query("PANE.SEND", {"paneId": pid, "text": f"cmd /c type \"{f}\"", "enter": "true"})
    t.start()
    last = f"line {lines} with some text"
    def done():
        ls = query("PANE.TEXT", {"paneId": pid, "last": "3"}).get("lines") or []
        return any(last in (l or "") for l in ls)
    wait(done, 600, "type finished", 0.1)
    ms = (time.monotonic() - t0) * 1000
    t.join(30)
    log(f"[in app: cmd /c type {f.stat().st_size // 1024} KB] {ms:.0f} ms to last line in the app buffer")
    log("[cpu during first 6 s of `type`] " + sample.get("cpu", "n/a"))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--bin")
    ap.add_argument("--panes", type=int, default=6)
    ap.add_argument("--lines", type=int, default=50000)
    ap.add_argument("--skip-throughput", action="store_true")
    ap.add_argument("--agent-chat", action="store_true", help="Agent Chat (WebView2) visible on startup, the default setting")
    ap.add_argument("--profile", action="store_true", help="only sample CPU per process/thread while `type` streams")
    ap.add_argument("--app", default="ShepherdTerm.exe", help="app exe name in --bin (ShepherdTermX.exe = the Avalonia app)")
    ap.add_argument("--startup-only", action="store_true", help="cold and warm-daemon startup only (no splits/restore; the Avalonia preview has one pane)")
    a = ap.parse_args()
    app_exe, daemon_exe = find_bins(a.bin, a.app)
    for p in (APP_PIPE, DAEMON_PIPE):
        if pipe_exists(p):
            sys.exit(f"{PIPE_ROOT}{p} exists: another perf instance is running")
    prepare_home(restore=True, agent_chat=a.agent_chat)
    inst = Instance(app_exe, daemon_exe)
    try:
        # 1. Cold: no daemon; the app starts one.
        t0 = time.monotonic(); inst.start_app()
        t_pipe, first, _, n = time_to_prompts(t0, 1)
        log(f"[startup cold, app starts daemon] app pipe {t_pipe*1000:.0f} ms, first prompt {first*1000:.0f} ms ({n} pane)")
        st = query("STATUS")
        if st.get("pid") not in (None, inst.app.pid):
            raise RuntimeError(f"pipe answered by pid {st.get('pid')}, not ours ({inst.app.pid})")

        if a.profile:
            profile_type(inst, a.lines)
            return

        if a.startup_only:
            # Warm: daemon still running, app restarted (a fresh pane in the running daemon).
            for i in range(3):
                inst.kill_app()
                t0 = time.monotonic(); inst.start_app()
                t_pipe, first, _, n = time_to_prompts(t0, 1)
                log(f"[startup warm daemon #{i + 1}] app pipe {t_pipe*1000:.0f} ms, first prompt {first*1000:.0f} ms ({n} pane)")
            return

        # 2. Output throughput inside a pane (includes rendering).
        if not a.skip_throughput:
            script = REPO / "bench" / "perf" / "console-throughput.ps1"
            out = Path(tempfile.gettempdir()) / "sterm-perf" / "console-throughput.txt"
            before = out.read_text(encoding="utf-8", errors="replace") if out.exists() else ""
            pid = panes()[0]["id"]
            query("PANE.SEND", {"paneId": pid, "text": f"powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Tag sterm-app -Lines {a.lines}", "enter": "true"})
            wait(lambda: out.exists() and out.read_text(encoding="utf-8", errors="replace").count("sterm-app") > before.count("sterm-app"), 600, "throughput script", 0.5)
            log("[throughput in app] " + [l for l in out.read_text(encoding="utf-8").splitlines() if "sterm-app" in l][-1])

        # 3. Warm: daemon running, app restarted (reattach, 1 pane).
        time.sleep(2.5)  # autosave debounce
        inst.kill_app()
        t0 = time.monotonic(); inst.start_app()
        t_pipe, first, _, n = time_to_prompts(t0, 1)
        log(f"[startup warm daemon, reattach] app pipe {t_pipe*1000:.0f} ms, first prompt text {first*1000:.0f} ms ({n} pane)")

        # 4. N panes: split, let autosave write session.json, restart app (reattach N).
        for i in range(a.panes - 1):
            query("SPLIT.RIGHT" if i % 2 == 0 else "SPLIT.DOWN")
        wait(lambda: len(panes()) >= a.panes, 20, "splits")
        time.sleep(3)
        inst.kill_app()
        t0 = time.monotonic(); inst.start_app()
        t_pipe, first, last, n = time_to_prompts(t0, a.panes)
        log(f"[startup warm daemon, reattach {n} panes] app pipe {t_pipe*1000:.0f} ms, first {first*1000:.0f} ms, all {last*1000:.0f} ms")

        # 5. N restored panes with fresh shells (daemon gone, e.g. after reboot).
        inst.kill_all()
        t0 = time.monotonic(); inst.start_app()
        t_pipe, first, last, n = time_to_prompts(t0, a.panes)
        log(f"[startup cold, {n} restored panes, new shells] app pipe {t_pipe*1000:.0f} ms, first {first*1000:.0f} ms, all {last*1000:.0f} ms")
    finally:
        inst.kill_all()


if __name__ == "__main__":
    main()
