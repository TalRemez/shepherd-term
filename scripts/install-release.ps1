<#
.SYNOPSIS
    Installs cmux from a GitHub release (no .NET SDK or runtime needed).

.DESCRIPTION
    Downloads cmux-<version>-win-x64.zip (the latest release, or -Version) and its .sha256 from
    GitHub, verifies the SHA-256 (refuses on a missing or wrong checksum), and installs it to
    %LOCALAPPDATA%\Programs\cmux: adds that folder to the user PATH and creates a Start Menu
    shortcut, like scripts\install.ps1 (which builds from source and then installs through this
    script with -FromDirectory).

    The daemon keeps running after the app closes (it owns your shells), so an update must stop
    it or the old code keeps running. If cmux is running from the install directory the script
    stops unless you pass -Force, which closes it and its shells.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install-release.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install-release.ps1 -Version 1.2.3 -Force -Launch
.EXAMPLE
    irm https://raw.githubusercontent.com/TalRemez/cmux_windows/main/scripts/install-release.ps1 | iex
#>
[CmdletBinding()]
param(
    # Release to install (e.g. 1.2.3 or v1.2.3). Default: the latest release.
    [string]$Version,
    # GitHub owner/name to download from (forks).
    [string]$Repository = 'TalRemez/cmux_windows',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\cmux'),
    # Install an already-built folder instead of downloading (used by install.ps1).
    [string]$FromDirectory,
    # Stop a running cmux / cmux-daemon from the install directory (closes open cmux shells).
    [switch]$Force,
    [switch]$NoPath,
    [switch]$NoShortcut,
    [switch]$Launch
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Windows PowerShell's progress bar makes downloads very slow

function Get-CmuxRelease([string]$Repository, [string]$Version) {
    if ($Repository -notmatch '^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$') { throw "Invalid repository '$Repository' (expected owner/name)." }
    $api = "https://api.github.com/repos/$Repository/releases/" + $(if ($Version) { 'tags/v' + $Version.TrimStart('v', 'V') } else { 'latest' })
    try {
        Invoke-RestMethod -Uri $api -Headers @{ 'User-Agent' = 'cmux-install-release'; 'Accept' = 'application/vnd.github+json' }
    } catch {
        throw "Could not get the release from $api ($($_.Exception.Message)). For a 403, GitHub's rate limit was hit: try again later."
    }
}

function Get-VerifiedRelease($release, [string]$workDir) {
    $zipAsset = $release.assets | Where-Object { $_.name -like 'cmux-*-win-x64.zip' } | Select-Object -First 1
    if (-not $zipAsset) { throw "Release $($release.tag_name) has no cmux-*-win-x64.zip asset." }
    $shaAsset = $release.assets | Where-Object { $_.name -eq "$($zipAsset.name).sha256" } | Select-Object -First 1
    if (-not $shaAsset) { throw "Release $($release.tag_name) has no $($zipAsset.name).sha256; refusing to install an unverified download." }

    New-Item -ItemType Directory -Force $workDir | Out-Null
    $zip = Join-Path $workDir $zipAsset.name
    $shaFile = "$zip.sha256"
    Write-Host "Downloading $($zipAsset.name)..."
    Invoke-WebRequest -UseBasicParsing -Uri $zipAsset.browser_download_url -OutFile $zip -Headers @{ 'User-Agent' = 'cmux-install-release' }
    Invoke-WebRequest -UseBasicParsing -Uri $shaAsset.browser_download_url -OutFile $shaFile -Headers @{ 'User-Agent' = 'cmux-install-release' }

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

# 1. Get the files to install.
$work = $null
if ($FromDirectory) {
    $source = $FromDirectory
} else {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $release = Get-CmuxRelease $Repository $Version
    Write-Host "Installing cmux $($release.tag_name) from $Repository"
    $work = Join-Path ([IO.Path]::GetTempPath()) ('cmux-install-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    $source = Get-VerifiedRelease $release $work
}
foreach ($exe in 'cmuxw.exe', 'cmux.exe', 'cmux-daemon.exe') {
    if (-not (Test-Path (Join-Path $source $exe))) { throw "$exe is missing from $source; nothing was installed." }
}

# 2. Stop cmux processes running from the install directory (only those).
$installFull = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\') + '\'
$running = Get-Process cmuxw, cmux-daemon -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($installFull, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    if (-not $Force) {
        $names = ($running | ForEach-Object { "$($_.Name) (pid $($_.Id))" }) -join ', '
        throw "cmux is running from $InstallDir ($names). Close it, or re-run with -Force to stop it (open cmux shells will be closed)."
    }
    Write-Warning 'Stopping running cmux and its daemon (open cmux shells will be closed)...'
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

if (-not $NoPath) {
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @($userPath -split ';' | Where-Object { $_ })
    if ($entries -notcontains $InstallDir) {
        [Environment]::SetEnvironmentVariable('Path', (($entries + $InstallDir) -join ';'), 'User')
        Write-Host 'Added to user PATH (open a new terminal to use `cmux`).'
    }
}

if (-not $NoShortcut) {
    $shortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\cmux.lnk'
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
    $shortcut.TargetPath = Join-Path $InstallDir 'cmuxw.exe'
    $shortcut.WorkingDirectory = $env:USERPROFILE
    $shortcut.Save()
    Write-Host 'Start Menu shortcut: cmux'
}

if ($Launch) {
    # Launch through Explorer so cmux (and its daemon and shells) get a clean user environment,
    # not whatever this script's caller has set (e.g. NO_COLOR from an agent's tool environment).
    Start-Process explorer.exe -ArgumentList ('"' + (Join-Path $InstallDir 'cmuxw.exe') + '"')
}
