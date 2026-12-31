<#
.SYNOPSIS
    Builds the release zip: ShepherdTerm-<version>-win-x64.zip plus its .sha256.

.DESCRIPTION
    Publishes the desktop app (ShepherdTerm.exe), the CLI (sterm.exe) and the session daemon
    (sterm-daemon.exe) self-contained and ReadyToRun for win-x64 (users don't need .NET) into one folder,
    plus the deprecated cmux.exe (a copy of sterm.exe for agent hooks written before the rename;
    the CLI project's publish adds it), adds README.md, LICENSE, the Teams flow package and install-release.ps1, zips the folder
    (files at the zip root) and writes the SHA-256 in sha256sum format ("<hash>  <file>").

    Used by .github/workflows/release.yml; runs locally too.

.EXAMPLE
    pwsh scripts/build-release.ps1 -Version 1.2.3
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Version,
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist')
)

$ErrorActionPreference = 'Stop'
$Version = $Version.TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not X.Y.Z or X.Y.Z-prerelease."
}

$repo = Split-Path -Parent $PSScriptRoot
$name = "ShepherdTerm-$Version-win-x64"
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$stage = Join-Path $OutputDir $name
$zip = Join-Path $OutputDir "$name.zip"
$sha = "$zip.sha256"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
Remove-Item $zip, $sha -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage | Out-Null

$projects = 'src\ShepherdTerm\ShepherdTerm.csproj', 'src\ShepherdTerm.Cli\ShepherdTerm.Cli.csproj', 'src\ShepherdTerm.Daemon\ShepherdTerm.Daemon.csproj'
foreach ($project in $projects) {
    # ReadyToRun: our assemblies ship precompiled (the runtime's already are), so the app, the
    # CLI (run by every agent hook) and the daemon skip most JIT work at startup. Still a normal
    # multi-file publish (never single-file: the daemon build id hashes the dlls).
    Write-Host "Publishing $project $Version (self-contained win-x64, ReadyToRun)..."
    dotnet publish (Join-Path $repo $project) -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true "-p:Version=$Version" -o $stage --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $project" }
}

foreach ($file in 'README.md', 'LICENSE', 'docs\teams-flow\sterm-teams-flow.zip', 'scripts\install-release.ps1') {
    Copy-Item (Join-Path $repo $file) $stage
}

foreach ($exe in 'ShepherdTerm.exe', 'sterm.exe', 'sterm-daemon.exe', 'cmux.exe') {
    if (-not (Test-Path (Join-Path $stage $exe))) { throw "$exe is missing from the publish folder." }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($sha, "$hash  $name.zip`n", [Text.Encoding]::ASCII)

Write-Host "Built $zip"
Write-Host "SHA-256 $hash"
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "zip=$zip"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "sha256=$sha"
}
