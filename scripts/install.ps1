<#
.SYNOPSIS
    Builds Shepherd Term from source and installs it for the current user.

.DESCRIPTION
    Publishes the desktop app (ShepherdTerm.exe), the CLI (sterm.exe) and the session daemon
    (sterm-daemon.exe) as framework-dependent win-x64 builds, copies them to the install
    directory, adds that directory to the user PATH and creates a Start Menu shortcut
    (the install steps live in install-release.ps1, which installs prebuilt releases without
    the .NET SDK).

    The daemon keeps running after the app closes (it owns your shells), so an update
    must stop it or the old code keeps running. If Shepherd Term is running from the install
    directory the script stops unless you pass -Force, which closes it and its shells.

    Formerly cmux: an existing cmux install is left alone (side by side) unless you pass
    -UninstallLegacyCmux, which stops the old cmux (its shells close), removes its install folder,
    shortcuts, PATH entry and Startup entries, and re-points cmux.exe agent hooks at sterm.exe.
    %LOCALAPPDATA%\cmux (the cmux data) is always kept; Shepherd Term copies it on first start.

    -ClaudeHooks then connects Claude Code to Shepherd Term (sterm integrate claude --bell): five async
    "sterm hook" entries in ~/.claude/settings.json (backed up first; only Shepherd Term's entries are
    touched) and the terminal bell for "needs you". Run it again any time; it is idempotent.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Force -Launch
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -ClaudeHooks
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -UninstallLegacyCmux -Launch
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\ShepherdTerm'),
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    # Stop a running Shepherd Term / sterm-daemon from the install directory (closes open Shepherd Term shells).
    [switch]$Force,
    [switch]$NoPath,
    [switch]$NoShortcut,
    [switch]$DesktopShortcut,
    [switch]$Launch,
    # Switch over from cmux (the former name): remove the old install; keeps %LOCALAPPDATA%\cmux.
    [switch]$UninstallLegacyCmux,
    [string]$LegacyInstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\cmux'),
    # Connect Claude Code: run `sterm integrate claude --bell` from the install folder.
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

$projects = 'src\ShepherdTerm\ShepherdTerm.csproj', 'src\ShepherdTerm.Cli\ShepherdTerm.Cli.csproj', 'src\ShepherdTerm.Daemon\ShepherdTerm.Daemon.csproj'
foreach ($project in $projects) {
    Write-Host "Publishing $project ($Configuration)..."
    dotnet publish (Join-Path $repo $project) -c $Configuration -r win-x64 --self-contained false -o $stage --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $project" }
}

# 2. Stop a running Shepherd Term from the install directory (only with -Force), copy, PATH, shortcuts,
#    the cmux switch-over (-UninstallLegacyCmux), launch: shared with the release installer.
$installArgs = @{
    FromDirectory = $stage; InstallDir = $InstallDir; Force = $Force; NoPath = $NoPath; NoShortcut = $NoShortcut
    DesktopShortcut = $DesktopShortcut; Launch = $Launch; UninstallLegacyCmux = $UninstallLegacyCmux; LegacyInstallDir = $LegacyInstallDir
}
& (Join-Path $PSScriptRoot 'install-release.ps1') @installArgs

$stermExe = Join-Path $InstallDir 'sterm.exe'
if ($ClaudeHooks) {
    # The installed sterm.exe writes its own path into the hooks, so they survive the next rebuild.
    & $stermExe integrate claude --bell
    if ($LASTEXITCODE -ne 0) { Write-Warning "sterm integrate claude failed (exit $LASTEXITCODE); Shepherd Term itself is installed." }
} else {
    Write-Host 'To connect Claude Code (status colors, attention, resume): sterm integrate claude --bell'
}

