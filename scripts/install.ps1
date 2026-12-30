<#
.SYNOPSIS
    Builds cmux from source and installs it for the current user.

.DESCRIPTION
    Publishes the desktop app (cmuxw.exe), the CLI (cmux.exe) and the session daemon
    (cmux-daemon.exe) as framework-dependent win-x64 builds, copies them to the install
    directory, adds that directory to the user PATH and creates a Start Menu shortcut
    (the install steps live in install-release.ps1, which installs prebuilt releases without
    the .NET SDK).

    The daemon keeps running after the app closes (it owns your shells), so an update
    must stop it or the old code keeps running. If cmux is running from the install
    directory the script stops unless you pass -Force, which closes it and its shells.

    -ClaudeHooks then connects Claude Code to cmux (cmux integrate claude --bell): five async
    "cmux hook" entries in ~/.claude/settings.json (backed up first; only cmux's entries are
    touched) and the terminal bell for "needs you". Run it again any time; it is idempotent.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Force -Launch
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -ClaudeHooks
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\cmux'),
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    # Stop a running cmux / cmux-daemon from the install directory (closes open cmux shells).
    [switch]$Force,
    [switch]$NoPath,
    [switch]$NoShortcut,
    [switch]$Launch,
    # Connect Claude Code: run `cmux integrate claude --bell` from the install folder.
    [switch]$ClaudeHooks
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK not found. Install the .NET 10 SDK first: winget install Microsoft.DotNet.SDK.10'
}
if (-not ((dotnet --list-sdks) -match '^10\.')) {
    throw '.NET 10 SDK not found (dotnet --list-sdks). Install it: winget install Microsoft.DotNet.SDK.10'
}

# 1. Build into a staging folder so a failed build never leaves a half-updated install.
$stage = Join-Path $repo 'publish\install-stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

$projects = 'src\Cmux\Cmux.csproj', 'src\Cmux.Cli\Cmux.Cli.csproj', 'src\Cmux.Daemon\Cmux.Daemon.csproj'
foreach ($project in $projects) {
    Write-Host "Publishing $project ($Configuration)..."
    dotnet publish (Join-Path $repo $project) -c $Configuration -r win-x64 --self-contained false -o $stage --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $project" }
}

# 2. Stop a running cmux from the install directory (only with -Force), copy, PATH, shortcut,
#    launch: shared with the release installer.
$installArgs = @{ FromDirectory = $stage; InstallDir = $InstallDir; Force = $Force; NoPath = $NoPath; NoShortcut = $NoShortcut; Launch = $Launch }
& (Join-Path $PSScriptRoot 'install-release.ps1') @installArgs

$cmuxExe = Join-Path $InstallDir 'cmux.exe'
if ($ClaudeHooks) {
    # The installed cmux.exe writes its own path into the hooks, so they survive the next rebuild.
    & $cmuxExe integrate claude --bell
    if ($LASTEXITCODE -ne 0) { Write-Warning "cmux integrate claude failed (exit $LASTEXITCODE); cmux itself is installed." }
} else {
    Write-Host 'To connect Claude Code (status colors, attention, resume): cmux integrate claude --bell'
}

