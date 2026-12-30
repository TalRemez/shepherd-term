<#
.SYNOPSIS
    Shell integration for the demo's "shell" pane: OSC 133 prompt marks, so every command typed
    at this prompt becomes a cmux command block (✓ / ✗ + exit code in the gutter).

.DESCRIPTION
    Load it into the current PowerShell session (Windows PowerShell 5.1 or PowerShell 7):

        . .\demo\shell\demo-commands.ps1
        # or, independent of the execution policy (what the "cmux demo 2" preset types):
        Invoke-Expression (Get-Content -Raw -LiteralPath .\demo\shell\demo-commands.ps1)

    It replaces this session's prompt with a short one that prints the marks a shell-integrated
    terminal expects (like Windows Terminal's PowerShell snippet):

        OSC 133;D;<exit>  previous command finished (exit code; 0 = ✓)
        OSC 133;A         prompt starts      (+ OSC 9;9 current directory)
        OSC 133;B         prompt ends, command input starts
        OSC 133;C         command starts running (from PSConsoleHostReadLine)

    Nothing outside this session changes (no profile edits). The commands are then typed at the
    real prompt, one after another, e.g. by the recorder:

        cmux send --pane <shell pane id> --text "git log --oneline -3" --enter

    The list the recorder uses is demo/shell/commands.txt; $CmuxDemoCommands holds the same list.
#>

# $PSScriptRoot is empty under Invoke-Expression; the preset starts the pane in the repo root.
$__cmuxDemoDir = if ($PSScriptRoot) { $PSScriptRoot } else { Join-Path (Get-Location).ProviderPath 'demo\shell' }
$global:CmuxDemoCommands = @(Get-Content -LiteralPath (Join-Path $__cmuxDemoDir 'commands.txt') -ErrorAction SilentlyContinue |
    Where-Object { $_ -and -not $_.StartsWith('#') })

$global:__CmuxDemoLastHistoryId = -1

function global:prompt {
    # Must be first: the status of the command that just ran.
    $ok = $?
    $nativeCode = $global:LASTEXITCODE
    $e = [char]27
    $b = [char]7
    $out = ''

    $last = Get-History -Count 1
    if ($global:__CmuxDemoLastHistoryId -ne -1) {
        if (-not $last -or $last.Id -eq $global:__CmuxDemoLastHistoryId) {
            $out += "$e]133;D$b"                       # empty line: no command ran
        } else {
            $code = if ($ok) { 0 } elseif ($nativeCode) { $nativeCode } else { 1 }
            $out += "$e]133;D;$code$b"
        }
    }
    $global:__CmuxDemoLastHistoryId = if ($last) { $last.Id } else { 0 }

    $loc = $ExecutionContext.SessionState.Path.CurrentLocation
    $out += "$e]133;A$b$e]9;9;`"$($loc.ProviderPath)`"$b"
    $out += "$e[38;5;111mPS$e[0m $e[38;5;246m$(Split-Path -Leaf $loc.ProviderPath)$e[0m> "
    $out += "$e]133;B$b"
    return $out
}

# 133;C when Enter is pressed (the command starts). Wrap whatever reads the line now (PSReadLine
# or a profile's own wrapper).
if (Get-Command PSConsoleHostReadLine -ErrorAction SilentlyContinue) {
    if (-not $global:__CmuxDemoOriginalReadLine) {
        $global:__CmuxDemoOriginalReadLine = $function:PSConsoleHostReadLine
    }
    function global:PSConsoleHostReadLine {
        $line = & $global:__CmuxDemoOriginalReadLine
        [Console]::Write("$([char]27)]133;C$([char]7)")
        return $line
    }
}

Clear-Host
