<#
.SYNOPSIS
  Runs app_memory.ps1 several times (each in its own instance) and prints the median and spread,
  plus the app's own "memory after 20 s" line (managed heap, GC committed) from the startup log.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File bench\perf\app_memory_runs.ps1 -Exe C:\tmp\ava\ShepherdTermX.exe -Tag base -N 5
  powershell -ExecutionPolicy Bypass -File bench\perf\app_memory_runs.ps1 -Exe C:\tmp\ava\ShepherdTermX.exe -Tag conserve -Env "DOTNET_GCConserveMemory=5"

  -Env "A=1;B=2" sets environment variables for the started app (experiments).
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Tag = 'runs',
    [int] $N = 3,
    [int] $Seconds = 40,
    [string] $Env = ''
)
$ErrorActionPreference = 'Stop'
$set = @()
foreach ($kv in ($Env -split ';' | Where-Object { $_ })) {
    $k, $v = $kv -split '=', 2
    Set-Item "env:$k" $v
    $set += $k
}
$ws = @(); $pr = @()
try {
    for ($i = 1; $i -le $N; $i++) {
        $inst = ("mem$Tag$i" -replace '[^A-Za-z0-9]', '')
        $line = & (Join-Path $PSScriptRoot 'app_memory.ps1') -Exe $Exe -Instance $inst -Seconds $Seconds
        $log = Join-Path $env:TEMP "sterm-$inst-home\logs\startup-avalonia.log"
        $mem = if (Test-Path $log) { (Select-String -Path $log -Pattern 'memory after' | Select-Object -Last 1).Line } else { '' }
        if ($line -match 'working set (\d+) MB, private (\d+) MB') { $ws += [int]$Matches[1]; $pr += [int]$Matches[2] }
        "$Tag #$i $line"
        if ($mem) { "    $($mem.Trim())" }
    }
}
finally {
    foreach ($k in $set) { Remove-Item "env:$k" }
}
$ws = @($ws | Sort-Object); $pr = @($pr | Sort-Object)
if ($ws.Count -gt 0) {
    "[$Tag] working set median $($ws[[int][math]::Floor($ws.Count / 2)]) MB ($($ws -join ' / ')), private median $($pr[[int][math]::Floor($pr.Count / 2)]) MB ($($pr -join ' / '))"
}
