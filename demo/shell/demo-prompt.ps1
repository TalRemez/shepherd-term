<#
.SYNOPSIS
    Neutral PowerShell environment for every pane of the Shepherd Term demo (teaser recording).

.DESCRIPTION
    The demo panes start Windows PowerShell without any profile (no oh-my-posh, no user name in
    the prompt) and run this script first:

        powershell.exe -NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -File <demo>\shell\demo-prompt.ps1

    It sets up, for this session only:
      - a generic prompt, "PS ~/shop-api> " (the folder under <demo>\projects, else "PS ~> "),
        that prints shell-integration marks, so every command becomes a Shepherd Term command block
        (check / cross + exit code in the gutter):
            OSC 133;D;<exit>  previous command finished (exit code; 0 = success)
            OSC 133;A         prompt starts
            OSC 133;B         prompt ends, command input starts
            OSC 133;C         command starts running (from PSConsoleHostReadLine)
        No OSC 7 / 9;9 current directory: nothing shows the real path.
      - PSReadLine without the user's history or history-based predictions (they could show
        commands typed outside the demo);
      - a neutral window title (the project name);
      - `claude`: starts the scripted fake agent (..\agents\fake-agent.ps1) with the role that
        belongs to the current project folder (shop-api = api, web-client = frontend,
        docs = docs). Extra arguments are passed through. STERM_DEMO_SPEED sets -Speed,
        STERM_DEMO_CLI the sterm.exe the agent reports its state with.

    Nothing outside this session changes. <demo> is the folder this script's parent lives in
    (the recorder copies the kit to C:\Users\Public\sterm-demo, a path without a user name).
#>

$global:ShepherdTermDemoRoot = Split-Path -Parent $PSScriptRoot
$global:ShepherdTermDemoProjects = Join-Path $global:ShepherdTermDemoRoot 'projects'
$global:__ShepherdTermDemoLastHistoryId = -1

function global:Get-ShepherdTermDemoLocationName {
    $here = (Get-Location).ProviderPath
    if ($here -and $here.StartsWith($global:ShepherdTermDemoProjects + '\', [StringComparison]::OrdinalIgnoreCase)) {
        return '~/' + ($here.Substring($global:ShepherdTermDemoProjects.Length + 1) -replace '\\', '/')
    }
    return '~'
}

function global:prompt {
    # Must be first: the status of the command that just ran.
    $ok = $?
    $nativeCode = $global:LASTEXITCODE
    $e = [char]27
    $b = [char]7
    $out = ''

    $last = Get-History -Count 1
    if ($global:__ShepherdTermDemoLastHistoryId -ne -1) {
        if (-not $last -or $last.Id -eq $global:__ShepherdTermDemoLastHistoryId) {
            $out += "$e]133;D$b"                       # empty line: no command ran
        } else {
            $code = if ($ok) { 0 } elseif ($nativeCode) { $nativeCode } else { 1 }
            $out += "$e]133;D;$code$b"
        }
    }
    $global:__ShepherdTermDemoLastHistoryId = if ($last) { $last.Id } else { 0 }

    $name = Get-ShepherdTermDemoLocationName
    try { $Host.UI.RawUI.WindowTitle = $name.TrimStart('~', '/') } catch { }
    $out += "$e]133;A$b"
    $out += "$e[38;5;111mPS$e[0m $e[38;5;246m$name$e[0m> "
    $out += "$e]133;B$b"
    return $out
}

# PSReadLine: no history file (the user's history could leak into the recording), no predictions.
try {
    Import-Module PSReadLine -ErrorAction Stop
    Set-PSReadLineOption -HistorySaveStyle SaveNothing -HistorySavePath (Join-Path $PSScriptRoot '.demo-history.txt')
    try { Set-PSReadLineOption -PredictionSource None } catch { }   # PSReadLine 2.0 has no predictions
} catch { }

# 133;C when Enter is pressed (the command starts).
if (Get-Command PSConsoleHostReadLine -ErrorAction SilentlyContinue) {
    if (-not $global:__ShepherdTermDemoOriginalReadLine) {
        $global:__ShepherdTermDemoOriginalReadLine = $function:PSConsoleHostReadLine
    }
    function global:PSConsoleHostReadLine {
        $line = & $global:__ShepherdTermDemoOriginalReadLine
        [Console]::Write("$([char]27)]133;C$([char]7)")
        return $line
    }
}

function global:claude {
    $roles = @{ 'shop-api' = 'api'; 'web-client' = 'frontend'; 'docs' = 'docs' }
    $leaf = Split-Path -Leaf (Get-Location).ProviderPath
    $role = $roles[$leaf]
    if (-not $role) { $role = 'api' }
    $agentArgs = @('-NoLogo', '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', (Join-Path $global:ShepherdTermDemoRoot 'agents\fake-agent.ps1'), '-Role', $role)
    if ($env:STERM_DEMO_SPEED) { $agentArgs += @('-Speed', $env:STERM_DEMO_SPEED) }
    if ($env:STERM_DEMO_CLI) { $agentArgs += @('-StermPath', $env:STERM_DEMO_CLI) }
    & powershell.exe @agentArgs @args
}

Clear-Host
