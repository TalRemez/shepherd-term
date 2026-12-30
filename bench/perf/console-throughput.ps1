# Output throughput as seen from inside a terminal: run this script in conhost, Windows Terminal
# and a Shepherd Term pane, then compare the result lines. Writing to the console blocks until the
# terminal has consumed the output, so the elapsed time includes the terminal's processing.
#   conhost.exe powershell -NoProfile -File bench\perf\console-throughput.ps1 -Tag conhost
#   wt.exe -w new powershell -NoProfile -File bench\perf\console-throughput.ps1 -Tag wt
#   (in a Shepherd Term pane)  powershell -NoProfile -File bench\perf\console-throughput.ps1 -Tag sterm
param(
    [string]$Tag = 'unknown',
    [int]$Lines = 50000,
    [string]$Out = (Join-Path $env:TEMP 'sterm-perf\console-throughput.txt')
)

$dir = Split-Path $Out
New-Item -ItemType Directory -Force $dir | Out-Null
$file = Join-Path $dir "lines-$Lines.txt"
if (-not (Test-Path $file)) {
    $sb = [Text.StringBuilder]::new()
    for ($i = 1; $i -le $Lines; $i++) { [void]$sb.Append("line $i with some text`r`n") }
    [IO.File]::WriteAllText($file, $sb.ToString())
}
$kb = [int]((Get-Item $file).Length / 1KB)

$sw = [Diagnostics.Stopwatch]::StartNew()
cmd /c type "$file"
$tType = $sw.ElapsedMilliseconds

$sw.Restart()
[Console]::Out.Write([IO.File]::ReadAllText($file))
$tWrite = $sw.ElapsedMilliseconds

$sw.Restart()
1..$Lines | ForEach-Object { "line $_ with some text" }
$tLoop = $sw.ElapsedMilliseconds

$line = "{0} {1}: cmd type {2} KB = {3} ms; Console.Write {2} KB = {4} ms; 1..{5} | % = {6} ms" -f (Get-Date -Format 'HH:mm:ss'), $Tag, $kb, $tType, $tWrite, $Lines, $tLoop
Add-Content -Path $Out -Value $line
Write-Host $line
