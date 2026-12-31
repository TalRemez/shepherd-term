<#
.SYNOPSIS
  Memory and idle CPU of a Shepherd Term build (WPF ShepherdTerm.exe or Avalonia ShepherdTermX.exe)
  with one pane, in a SEPARATE instance (never the user's): --instance <name> --home <temp>.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File bench\perf\app_memory.ps1 -Exe C:\tmp\wpf-bin\ShepherdTerm.exe
  powershell -ExecutionPolicy Bypass -File bench\perf\app_memory.ps1 -Exe C:\tmp\ava-bin\ShepherdTermX.exe

  Starts the app (which starts its own sterm-daemon for the instance), waits -Seconds, then reports
  working set / private bytes of the app and the daemon and the app's CPU over the last 5 s.
  Stops only processes whose command line names this instance and whose exe is the one it started.
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Instance = 'memperf',
    [int] $Seconds = 15
)
$ErrorActionPreference = 'Stop'
$home2 = Join-Path $env:TEMP "sterm-$Instance-home"
if (Test-Path $home2) { Remove-Item -Recurse -Force $home2 }
New-Item -ItemType Directory -Force $home2 | Out-Null
@{
    teamsNotificationsEnabled = $false; teamsMessageCardEnabled = $false; agentChatVisibleOnStartup = $false
    restoreSessionOnStartup = $false; confirmOnClose = $false; checkForUpdatesAutomatically = $false
    defaultShell = 'cmd.exe'; attentionPlaySound = $false; agentStatusPopWindow = $false
} | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $home2 'settings.json')

function Ours([string]$name) {
    Get-CimInstance Win32_Process | Where-Object { $_.Name -eq $name -and $_.CommandLine -match "--instance\s+$Instance(\s|$)" }
}

$daemonExe = Join-Path (Split-Path $Exe) 'sterm-daemon.exe'
$app = Start-Process -FilePath $Exe -ArgumentList '--instance', $Instance, '--home', $home2 -PassThru
try {
    Start-Sleep -Seconds ($Seconds - 5)
    $p = Get-Process -Id $app.Id
    $cpu0 = $p.TotalProcessorTime.TotalMilliseconds
    Start-Sleep -Seconds 5
    $p.Refresh()
    $cpu = ($p.TotalProcessorTime.TotalMilliseconds - $cpu0) / 5000 * 100
    $daemon = Ours 'sterm-daemon.exe' | Where-Object { $_.ExecutablePath -eq $daemonExe } | Select-Object -First 1
    $d = if ($daemon) { Get-Process -Id $daemon.ProcessId } else { $null }
    $line = "[memory {0}] app working set {1:F0} MB, private {2:F0} MB, idle CPU {3:F1}% (of one core); daemon working set {4:F0} MB, private {5:F0} MB" -f `
        (Split-Path $Exe -Leaf), ($p.WorkingSet64 / 1MB), ($p.PrivateMemorySize64 / 1MB), $cpu, `
        ($(if ($d) { $d.WorkingSet64 / 1MB } else { 0 })), ($(if ($d) { $d.PrivateMemorySize64 / 1MB } else { 0 }))
    $line
    $out = Join-Path $env:TEMP 'sterm-perf\results.txt'
    New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
    Add-Content $out ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $line)
}
finally {
    if (-not $app.HasExited) { Stop-Process -Id $app.Id -Force }
    foreach ($proc in Ours 'sterm-daemon.exe') {
        if ($proc.ExecutablePath -eq $daemonExe) { Stop-Process -Id $proc.ProcessId -Force }
    }
}
