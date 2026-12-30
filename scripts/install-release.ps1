<#
.SYNOPSIS
    Installs Shepherd Term from a GitHub release (no .NET SDK or runtime needed).

.DESCRIPTION
    Downloads ShepherdTerm-<version>-win-x64.zip (the latest release, or -Version) and its .sha256
    from GitHub, verifies the SHA-256 (refuses on a missing or wrong checksum), and installs it to
    %LOCALAPPDATA%\Programs\ShepherdTerm: adds that folder to the user PATH and creates a Start Menu
    shortcut "Shepherd Term", like scripts\install.ps1 (which builds from source and then installs
    through this script with -FromDirectory).

    The daemon keeps running after the app closes (it owns your shells), so an update must stop
    it or the old code keeps running. If Shepherd Term is running from the install directory the
    script stops unless you pass -Force, which closes it and its shells.

    Formerly cmux: an existing cmux install (%LOCALAPPDATA%\Programs\cmux) is left alone, so both
    can be installed side by side. The app copies (never moves) the cmux data folder
    %LOCALAPPDATA%\cmux to %LOCALAPPDATA%\ShepherdTerm on its first start. -UninstallLegacyCmux
    switches over completely: it stops cmuxw / cmux-daemon running from the old install folder
    (their shells close), removes that folder, its Start Menu / desktop shortcuts, its PATH entry
    and Startup entries (replaced by Shepherd Term ones), and re-points Claude Code / Codex hooks
    that still run cmux.exe at sterm.exe. %LOCALAPPDATA%\cmux (your cmux data) is kept as a backup.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install-release.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install-release.ps1 -Version 1.2.3 -Force -Launch
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install-release.ps1 -UninstallLegacyCmux -Launch
.EXAMPLE
    irm https://raw.githubusercontent.com/TalRemez/shepherd-term/main/scripts/install-release.ps1 | iex
#>
[CmdletBinding()]
param(
    # Release to install (e.g. 1.2.3 or v1.2.3). Default: the latest release.
    [string]$Version,
    # GitHub owner/name to download from (forks).
    [string]$Repository = 'TalRemez/shepherd-term',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\ShepherdTerm'),
    # Install an already-built folder instead of downloading (used by install.ps1).
    [string]$FromDirectory,
    # Stop a running Shepherd Term / sterm-daemon from the install directory (closes open Shepherd Term shells).
    [switch]$Force,
    [switch]$NoPath,
    [switch]$NoShortcut,
    # Also put a "Shepherd Term" shortcut on the desktop (done anyway when a cmux one is replaced).
    [switch]$DesktopShortcut,
    [switch]$Launch,
    # Remove the old cmux install (see the description). Keeps %LOCALAPPDATA%\cmux.
    [switch]$UninstallLegacyCmux,
    [string]$LegacyInstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\cmux')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Windows PowerShell's progress bar makes downloads very slow

function Get-ShepherdTermRelease([string]$Repository, [string]$Version) {
    if ($Repository -notmatch '^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$') { throw "Invalid repository '$Repository' (expected owner/name)." }
    $api = "https://api.github.com/repos/$Repository/releases/" + $(if ($Version) { 'tags/v' + $Version.TrimStart('v', 'V') } else { 'latest' })
    try {
        Invoke-RestMethod -Uri $api -Headers @{ 'User-Agent' = 'sterm-install-release'; 'Accept' = 'application/vnd.github+json' }
    } catch {
        throw "Could not get the release from $api ($($_.Exception.Message)). For a 403, GitHub's rate limit was hit: try again later."
    }
}

function Get-VerifiedRelease($release, [string]$workDir) {
    $zipAsset = $release.assets | Where-Object { $_.name -like 'ShepherdTerm-*-win-x64.zip' } | Select-Object -First 1
    if (-not $zipAsset) { throw "Release $($release.tag_name) has no ShepherdTerm-*-win-x64.zip asset." }
    $shaAsset = $release.assets | Where-Object { $_.name -eq "$($zipAsset.name).sha256" } | Select-Object -First 1
    if (-not $shaAsset) { throw "Release $($release.tag_name) has no $($zipAsset.name).sha256; refusing to install an unverified download." }

    New-Item -ItemType Directory -Force $workDir | Out-Null
    $zip = Join-Path $workDir $zipAsset.name
    $shaFile = "$zip.sha256"
    Write-Host "Downloading $($zipAsset.name)..."
    Invoke-WebRequest -UseBasicParsing -Uri $zipAsset.browser_download_url -OutFile $zip -Headers @{ 'User-Agent' = 'sterm-install-release' }
    Invoke-WebRequest -UseBasicParsing -Uri $shaAsset.browser_download_url -OutFile $shaFile -Headers @{ 'User-Agent' = 'sterm-install-release' }

    # sha256sum format: "<hash>  <file>" (a bare hash is accepted too).
    $expected = $null
    foreach ($line in Get-Content -LiteralPath $shaFile) {
        $parts = $line.Trim() -split '\s+', 2
        if ($parts[0] -match '^[0-9a-fA-F]{64}$' -and ($parts.Count -eq 1 -or $parts[1].TrimStart('*') -eq $zipAsset.name)) { $expected = $parts[0]; break }
    }
    if (-not $expected) { throw "$($shaAsset.name) has no SHA-256 for $($zipAsset.name); refusing to install." }
    $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash
    if ($actual -ne $expected) {
        Remove-Item -LiteralPath $zip -Force
        throw "SHA-256 mismatch for $($zipAsset.name) (expected $expected, got $actual). The download was deleted; nothing was installed."
    }
    Write-Host "SHA-256 verified: $($actual.ToLowerInvariant())"

    $extract = Join-Path $workDir 'files'
    if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $extract)
    $extract
}

function Get-FullDir([string]$path) { [IO.Path]::GetFullPath($path).TrimEnd('\') + '\' }

# Processes with one of these names whose exe lives in $dir (never anything else).
function Get-ProcessesIn([string[]]$names, [string]$dir) {
    $full = Get-FullDir $dir
    @(Get-Process $names -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($full, [StringComparison]::OrdinalIgnoreCase) })
}

function New-Shortcut([string]$path, [string]$target) {
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($path)
    $shortcut.TargetPath = $target
    $shortcut.WorkingDirectory = $env:USERPROFILE
    $shortcut.Save()
}

# Shortcuts (*.lnk) in $folder whose target is inside $dir.
function Get-ShortcutsInto([string]$folder, [string]$dir) {
    if (-not (Test-Path -LiteralPath $folder)) { return @() }
    $full = Get-FullDir $dir
    $shell = New-Object -ComObject WScript.Shell
    @(Get-ChildItem -LiteralPath $folder -Filter '*.lnk' -File -ErrorAction SilentlyContinue | Where-Object {
        $target = $shell.CreateShortcut($_.FullName).TargetPath
        $target -and $target.StartsWith($full, [StringComparison]::OrdinalIgnoreCase)
    })
}

# 1. Get the files to install.
$work = $null
if ($FromDirectory) {
    $source = $FromDirectory
} else {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $release = Get-ShepherdTermRelease $Repository $Version
    Write-Host "Installing Shepherd Term $($release.tag_name) from $Repository"
    $work = Join-Path ([IO.Path]::GetTempPath()) ('sterm-install-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    $source = Get-VerifiedRelease $release $work
}
foreach ($exe in 'ShepherdTerm.exe', 'sterm.exe', 'sterm-daemon.exe') {
    if (-not (Test-Path (Join-Path $source $exe))) { throw "$exe is missing from $source; nothing was installed." }
}
$legacyPresent = Test-Path -LiteralPath (Join-Path $LegacyInstallDir 'cmuxw.exe')
if ($UninstallLegacyCmux -and (Get-FullDir $LegacyInstallDir) -eq (Get-FullDir $InstallDir)) {
    throw "-LegacyInstallDir and -InstallDir are the same folder ($InstallDir); nothing was changed."
}

# 2. Stop Shepherd Term processes running from the install directory (only those).
$running = Get-ProcessesIn @('ShepherdTerm', 'sterm-daemon') $InstallDir
if ($running) {
    if (-not $Force) {
        $names = ($running | ForEach-Object { "$($_.Name) (pid $($_.Id))" }) -join ', '
        throw "Shepherd Term is running from $InstallDir ($names). Close it, or re-run with -Force to stop it (open Shepherd Term shells will be closed)."
    }
    Write-Warning 'Stopping running Shepherd Term and its daemon (open Shepherd Term shells will be closed)...'
    $running | Stop-Process -Force
    Start-Sleep -Seconds 1
}

# 3. Install.
New-Item -ItemType Directory -Force $InstallDir | Out-Null
# Release zips are self-contained, install.ps1 builds are framework-dependent. Going from the
# first to the second, the release's runtime dlls (hostfxr.dll, ...) left in the folder would make
# the new exes start in self-contained mode and fail, so remove dlls the new build doesn't ship.
if ((Test-Path (Join-Path $InstallDir 'hostfxr.dll')) -and -not (Test-Path (Join-Path $source 'hostfxr.dll'))) {
    $sourceNames = @(Get-ChildItem -LiteralPath $source -File | ForEach-Object Name)
    Get-ChildItem -LiteralPath $InstallDir -File -Filter '*.dll' |
        Where-Object { $sourceNames -notcontains $_.Name } |
        Remove-Item -Force
    Write-Host 'Removed the previous self-contained runtime files.'
}
Copy-Item (Join-Path $source '*') $InstallDir -Recurse -Force
Write-Host "Installed to $InstallDir"
if ($work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
$stermExe = Join-Path $InstallDir 'sterm.exe'
$appExe = Join-Path $InstallDir 'ShepherdTerm.exe'

if (-not $NoPath) {
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @($userPath -split ';' | Where-Object { $_ })
    if ($entries -notcontains $InstallDir) {
        [Environment]::SetEnvironmentVariable('Path', (($entries + $InstallDir) -join ';'), 'User')
        Write-Host 'Added to user PATH (open a new terminal to use `sterm`).'
    }
}

$programs = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$desktop = [Environment]::GetFolderPath('Desktop')
if (-not $NoShortcut) {
    New-Shortcut (Join-Path $programs 'Shepherd Term.lnk') $appExe
    Write-Host 'Start Menu shortcut: Shepherd Term'
}
if ($DesktopShortcut) {
    New-Shortcut (Join-Path $desktop 'Shepherd Term.lnk') $appExe
    Write-Host 'Desktop shortcut: Shepherd Term'
}

# 4. Formerly cmux: switch over from the old install (only with -UninstallLegacyCmux).
if ($UninstallLegacyCmux) {
    $legacy = Get-ProcessesIn @('cmuxw', 'cmux-daemon', 'cmux') $LegacyInstallDir
    if ($legacy) {
        Write-Warning 'Stopping cmux and its daemon from the old install (open cmux shells will be closed)...'
        $legacy | Stop-Process -Force
        Start-Sleep -Seconds 1
    }

    # Startup entries that started the old cmux start Shepherd Term instead.
    $startup = Join-Path $programs 'Startup'
    foreach ($link in Get-ShortcutsInto $startup $LegacyInstallDir) {
        Remove-Item -LiteralPath $link.FullName -Force
        New-Shortcut (Join-Path $startup 'Shepherd Term.lnk') $appExe
        Write-Host "Startup entry $($link.Name) replaced by Shepherd Term"
    }
    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    if (Test-Path $runKey) {
        $legacyFull = Get-FullDir $LegacyInstallDir
        $values = Get-ItemProperty -LiteralPath $runKey
        foreach ($prop in $values.PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' -and "$($_.Value)".IndexOf($legacyFull, [StringComparison]::OrdinalIgnoreCase) -ge 0 }) {
            Remove-ItemProperty -LiteralPath $runKey -Name $prop.Name
            Set-ItemProperty -LiteralPath $runKey -Name 'Shepherd Term' -Value ('"' + $appExe + '"')
            Write-Host "Startup entry $($prop.Name) (Run key) replaced by Shepherd Term"
        }
    }

    # Shortcuts into the old install folder go; a desktop one gets a Shepherd Term replacement.
    foreach ($link in Get-ShortcutsInto $programs $LegacyInstallDir) {
        Remove-Item -LiteralPath $link.FullName -Force
        Write-Host "Removed Start Menu shortcut $($link.Name)"
    }
    foreach ($link in Get-ShortcutsInto $desktop $LegacyInstallDir) {
        Remove-Item -LiteralPath $link.FullName -Force
        New-Shortcut (Join-Path $desktop 'Shepherd Term.lnk') $appExe
        Write-Host "Desktop shortcut $($link.Name) replaced by Shepherd Term"
    }

    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @($userPath -split ';' | Where-Object { $_ })
    $legacyEntry = $LegacyInstallDir.TrimEnd('\')
    $kept = @($entries | Where-Object { [Environment]::ExpandEnvironmentVariables($_).Trim('"').TrimEnd('\') -ne $legacyEntry })
    if ($kept.Count -ne $entries.Count) {
        [Environment]::SetEnvironmentVariable('Path', ($kept -join ';'), 'User')
        Write-Host "Removed $LegacyInstallDir from the user PATH"
    }

    # Agent hooks that run the old cmux.exe: re-point them at sterm.exe (Install replaces cmux
    # entries in place; backups are made first). Only when they're there.
    $claudeSettings = if ($env:CLAUDE_CONFIG_DIR) { Join-Path $env:CLAUDE_CONFIG_DIR 'settings.json' } else { Join-Path $env:USERPROFILE '.claude\settings.json' }
    if ((Test-Path -LiteralPath $claudeSettings) -and ((Get-Content -LiteralPath $claudeSettings -Raw) -match 'cmux(\.exe)?(\\")? hook')) {
        & $stermExe integrate claude
        if ($LASTEXITCODE -ne 0) { Write-Warning "sterm integrate claude failed (exit $LASTEXITCODE); re-run it by hand." }
    }
    $codexConfig = if ($env:CODEX_HOME) { Join-Path $env:CODEX_HOME 'config.toml' } else { Join-Path $env:USERPROFILE '.codex\config.toml' }
    if ((Test-Path -LiteralPath $codexConfig) -and ((Get-Content -LiteralPath $codexConfig -Raw) -match 'cmux(\.exe)?", *"hook"')) {
        & $stermExe integrate codex
        if ($LASTEXITCODE -ne 0) { Write-Warning "sterm integrate codex failed (exit $LASTEXITCODE); re-run it by hand." }
    }

    if (Test-Path -LiteralPath $LegacyInstallDir) {
        Remove-Item -LiteralPath $LegacyInstallDir -Recurse -Force
        Write-Host "Removed the old cmux install $LegacyInstallDir"
    }
    Write-Host "Kept your cmux data in $(Join-Path $env:LOCALAPPDATA 'cmux') as a backup (Shepherd Term copies it on first start)."
} elseif ($legacyPresent) {
    Write-Host "cmux (the former name) is still installed in $LegacyInstallDir; both can run side by side."
    Write-Host 'To switch over completely, re-run with -UninstallLegacyCmux (keeps %LOCALAPPDATA%\cmux as a backup).'
}

if ($Launch) {
    # Launch through Explorer so Shepherd Term (and its daemon and shells) get a clean user environment,
    # not whatever this script's caller has set (e.g. NO_COLOR from an agent's tool environment).
    Start-Process explorer.exe -ArgumentList ('"' + $appExe + '"')
}
