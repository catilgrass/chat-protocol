<#
.SYNOPSIS
  Builds chatproto.exe — one self-contained single-file executable.

.DESCRIPTION
  Produces dist\chatproto.exe: a Windows x64 single-file, self-contained publish that runs
  with no .NET installation and no side files.

  With -Offline the script first generates placeholder runtime packs from the machine's own
  installed .NET runtime (see make-offline-runtime-packs.ps1). That is only needed when
  nuget.org cannot be reached; the packages are build-time inputs and are never shipped.

.PARAMETER Offline
  Use the locally generated runtime packs instead of downloading them from nuget.org.

.PARAMETER OutputDir
  Where the executable is written. Defaults to ..\dist next to this script.

.EXAMPLE
  pwsh build\publish-single-exe.ps1 -Offline
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [string]$Configuration = 'Release',
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src\ChatProtoTestClient\ChatProtoTestClient.csproj'
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $repoRoot 'dist' }

if (-not (Test-Path $project)) { throw "project not found: $project" }

$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:EnableSingleFileAnalyzer=false',
    '-p:PublishTrimmed=false',
    '-p:DebugType=none',
    '-p:SatelliteResourceLanguages=en',
    '-o', $OutputDir,
    '--nologo'
)

if ($Offline) {
    Write-Host 'Generating offline runtime packs from the installed .NET runtime...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'make-offline-runtime-packs.ps1')

    # Keep NuGet's global packages folder inside the repo: the machine's user profile may not be writable.
    $env:NUGET_PACKAGES = Join-Path $repoRoot '.nuget'
    $publishArgs += @('--source', (Join-Path $repoRoot 'localpkgs'))
    Write-Host 'Publishing single-file executable (offline)...' -ForegroundColor Cyan
}
else {
    Write-Host 'Publishing single-file executable...' -ForegroundColor Cyan
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $OutputDir 'chatproto.exe'
if (-not (Test-Path $exe)) { throw "expected $exe was not produced" }

# Ship the double-click launchers next to the executable so the output folder is
# directly usable: chatproto.bat forwards arguments, start.bat shows a menu.
$launcherDir = Join-Path $repoRoot 'launcher'
if (Test-Path $launcherDir) {
    Copy-Item (Join-Path $launcherDir '*.bat') $OutputDir -Force
}

$file = Get-Item $exe
Write-Host ''
Write-Host ("Built {0}" -f $file.FullName) -ForegroundColor Green
Write-Host ("  size    {0:N1} MB" -f ($file.Length / 1MB))
Write-Host ("  runtime self-contained, win-x64, .NET {0}" -f '10')
if (Test-Path $launcherDir) {
    $bat = (Get-ChildItem (Join-Path $OutputDir '*.bat') | ForEach-Object { $_.Name }) -join ', '
    Write-Host ("  launchers {0}" -f $bat)
}
Write-Host ''
Write-Host 'Use it by double-clicking start.bat, or from a terminal:' -ForegroundColor Cyan
Write-Host ("  {0} conformance" -f $exe)
Write-Host ("  {0} selftest" -f $exe)
