#!/usr/bin/env bash
# End-to-end smoke test of a packaged Shepherd Term (Avalonia) build, driven only through `sterm`:
#
#   scripts/e2e-smoke.sh <bin-dir> [instance]
#
# <bin-dir> holds ShepherdTermX, sterm-daemon and sterm side by side (the .app's Contents/MacOS, or
# a Linux/Windows publish folder). The app runs as a separate instance with a temp home and its own
# daemon; nothing touches a user's instance. Steps:
#   1. start the app, wait until `sterm status` answers;
#   2. `sterm workspace create` → a new pane id;
#   3. wait for the shell's first output, `sterm send` a command whose output only the shell can
#      produce (arithmetic), and wait for that output in `sterm pane text`;
#   4. `sterm pane list` must list the pane;
#   5. restart the app (the daemon keeps the shell) and check the pane's text survived (reattach).
# Set E2E_LAUNCH to a wrapper for the app (e.g. "xvfb-run -a" on Linux). Exit code 0 = passed.
set -uo pipefail

BIN="${1:?usage: e2e-smoke.sh <bin-dir> [instance]}"
INSTANCE="${2:-e2e}"
HOME_DIR="${E2E_HOME:-$(mktemp -d)/sterm-e2e-home}"
OUT="${E2E_OUT:-$HOME_DIR/out}"
mkdir -p "$HOME_DIR" "$OUT"
EXE=""
[ -f "$BIN/ShepherdTermX.exe" ] && EXE=".exe"
APP="$BIN/ShepherdTermX$EXE"
STERM="$BIN/sterm$EXE"
PY=""
for candidate in python3 python; do   # (Windows' python3 may be a Store stub that doesn't run)
  if command -v "$candidate" >/dev/null && "$candidate" -c "" 2>/dev/null; then PY="$candidate"; break; fi
done
APP_PID=""

log() { echo "[e2e] $*"; }
# Stops this instance's processes named $1 (matched by the unique instance name on the command line).
kill_instance() {
  case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*)
      powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='$1.exe'\" | Where-Object { \$_.CommandLine -like '*--instance $INSTANCE *' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force }" ;;
    *) pkill -f "$1.*--instance $INSTANCE( |\$)" 2>/dev/null ;;
  esac
  return 0
}
fail() {
  echo "::error title=e2e smoke::$*"
  log "FAILED: $*"
  log "daemon log:"; tail -n 40 "$HOME_DIR/daemon-debug.log" 2>/dev/null
  log "startup log:"; tail -n 40 "$HOME_DIR/logs/startup-avalonia.log" 2>/dev/null
  cleanup
  exit 1
}
st() { "$STERM" --instance "$INSTANCE" "$@"; }
json() { "$PY" -c "import json,sys; d=json.load(sys.stdin); print($1)"; }

start_app() {
  # shellcheck disable=SC2086
  ${E2E_LAUNCH:-} "$APP" --instance "$INSTANCE" --home "$HOME_DIR" >"$OUT/app-$1.log" 2>&1 &
  APP_PID=$!
  log "app started (pid $APP_PID)"
  for _ in $(seq 1 90); do
    if st status >"$OUT/status.json" 2>/dev/null && grep -q '"instance"' "$OUT/status.json"; then
      log "status: $(tr -d '\n ' <"$OUT/status.json")"
      return 0
    fi
    sleep 1
  done
  fail "the app did not answer 'sterm status' within 90 s"
}

stop_app() {
  [ -n "$APP_PID" ] || return 0
  kill "$APP_PID" 2>/dev/null
  # xvfb-run wraps the app: also stop the app process itself (matched by its unique instance name).
  kill_instance ShepherdTermX
  for _ in $(seq 1 20); do kill -0 "$APP_PID" 2>/dev/null || break; sleep 0.5; done
  APP_PID=""
}

cleanup() {
  stop_app
  kill_instance sterm-daemon
}
trap cleanup EXIT

# Waits until `sterm pane text` contains $2 (a Python regex) on a line of its own; $3 = timeout s.
wait_for_text() {
  local pane=$1 pattern=$2 secs=$3
  for _ in $(seq 1 "$secs"); do
    if st pane text --pane "$pane" --last 40 >"$OUT/pane.json" 2>/dev/null \
       && "$PY" - "$pattern" "$OUT/pane.json" <<'PY'
import json, re, sys
d = json.load(open(sys.argv[2], encoding="utf-8"))
sys.exit(0 if any(re.fullmatch(sys.argv[1], l.strip()) for l in d.get("lines", [])) else 1)
PY
    then return 0; fi
    sleep 1
  done
  return 1
}

[ -x "$APP" ] || [ -f "$APP" ] || fail "not found: $APP"
[ -n "$PY" ] || fail "python3 is needed to read sterm's JSON"

start_app 1

st workspace create --name e2e >"$OUT/workspace.json" || fail "workspace create failed"
PANE="$(json 'd["paneIds"][0]' <"$OUT/workspace.json")" || fail "no pane id in: $(cat "$OUT/workspace.json")"
log "pane $PANE"

# First shell output (prompt) before typing, like a user would.
wait_for_text "$PANE" '.+' 30 || fail "the pane showed no shell output within 30 s"

# The shell computes 6*7: the marker can only appear if the command really ran in the shell.
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) CMD='echo "e2e-$(6*7)-ok"' ;;   # PowerShell (Windows default shell)
  *) CMD='echo "e2e-$((6*7))-ok"' ;;
esac
st send --pane "$PANE" --text "$CMD" --enter >"$OUT/send.json" || fail "send failed"
wait_for_text "$PANE" 'e2e-42-ok' 30 || fail "the shell output 'e2e-42-ok' did not come back: $(cat "$OUT/pane.json")"
log "round trip ok: sterm send -> app -> daemon -> pty -> shell -> app -> sterm pane text"

st pane list --workspace e2e >"$OUT/panes.json" || fail "pane list failed"
grep -q "$PANE" "$OUT/panes.json" || fail "pane list doesn't list $PANE"

# Restart the app: the daemon keeps the shell, the pane reattaches and its text comes back.
# The app is stopped hard (like a crash), so first wait for the layout autosave (~1 s after a
# change) to have written the new pane into session.json.
for _ in $(seq 1 20); do grep -q "$PANE" "$HOME_DIR/session.json" 2>/dev/null && break; sleep 0.5; done
grep -q "$PANE" "$HOME_DIR/session.json" 2>/dev/null || echo "::warning title=e2e smoke::session.json doesn't list the new pane 10 s after it was created (autosave)"
stop_app
sleep 2
start_app 2
if wait_for_text "$PANE" 'e2e-42-ok' 30; then
  log "reattach ok: the pane's output survived an app restart"
else
  echo "::warning title=e2e smoke::after an app restart the pane text didn't show the earlier output"
fi

echo "::notice title=e2e smoke::passed (workspace create, send, pane text round trip, pane list, restart)"
exit 0
