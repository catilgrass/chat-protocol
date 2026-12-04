# Builds offline placeholder runtime packs for the .NET 10.0.6 runtime.
#
# The machine has no network, and `dotnet publish -p:PublishSingleFile=true` needs the
# Microsoft.*.App.Runtime.<rid> packages so it can read each framework's RuntimeList.xml.
# The list is what tells the single-file bundler which assemblies come from the shared
# framework and must NOT be embedded in the executable.
#
# This script generates that list from the installed shared runtime, then packs it with the
# runtime's own files. The packages are build-time placeholders only; they are never shipped.

$ErrorActionPreference = 'Stop'

$dotnetRoot = 'C:\Program Files\dotnet'
$version = '10.0.6'
$shared = Join-Path $dotnetRoot "shared\Microsoft.NETCore.App\$version"
$fxr = Join-Path $dotnetRoot "host\fxr\$version"
$pkgRoot = 'D:\AgentProject\Chatprot\localpkgs'
$workRoot = 'D:\AgentProject\Chatprot\_shim'

$tfm = 'net10.0'
$rid = 'win-x64'

function Get-PublicKeyToken($assemblyName) {
  $token = $assemblyName.GetPublicKeyToken()
  if ($null -eq $token -or $token.Length -eq 0) { return $null }
  return ([System.BitConverter]::ToString($token) -replace '-', '').ToLowerInvariant()
}

function New-RuntimePack {
  param(
    [string]$Id,
    [string]$FrameworkName,
    [string]$SourceDir,
    [string[]]$ExtraNativeDirs,
    [switch]$IncludeNative
  )

  $work = Join-Path $workRoot $Id
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
  $lib = Join-Path $work "runtimes\$rid\lib\$tfm"
  $native = Join-Path $work "runtimes\$rid\native"
  $data = Join-Path $work 'data'
  New-Item -ItemType Directory -Force -Path $lib, $native, $data, (Join-Path $work "lib\$tfm") | Out-Null

  $managed = @()
  $natives = @()

  foreach ($file in Get-ChildItem $SourceDir -File) {
    if ($file.Extension -notin '.dll', '.exe') { continue }

    $assemblyName = $null
    try { $assemblyName = [System.Reflection.AssemblyName]::GetAssemblyName($file.FullName) } catch { $assemblyName = $null }

    if ($null -ne $assemblyName) {
      Copy-Item $file.FullName (Join-Path $lib $file.Name) -Force
      $managed += [pscustomobject]@{
        Name    = $assemblyName.Name
        Path    = "runtimes/$rid/lib/$tfm/$($file.Name)"
        Token   = Get-PublicKeyToken $assemblyName
        Version = if ($assemblyName.Version) { $assemblyName.Version.ToString() } else { '0.0.0.0' }
        FileVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion
      }
    }
    elseif ($IncludeNative) {
      Copy-Item $file.FullName (Join-Path $native $file.Name) -Force
      $natives += [pscustomobject]@{
        Path    = "runtimes/$rid/native/$($file.Name)"
        FileVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion
      }
    }
  }

  foreach ($extra in $ExtraNativeDirs) {
    foreach ($file in Get-ChildItem $extra -File -ErrorAction SilentlyContinue) {
      if ($file.Extension -notin '.dll', '.exe') { continue }
      if (Test-Path (Join-Path $native $file.Name)) { continue }
      try { $null = [System.Reflection.AssemblyName]::GetAssemblyName($file.FullName); continue } catch { }
      Copy-Item $file.FullName (Join-Path $native $file.Name) -Force
      $natives += [pscustomobject]@{
        Path    = "runtimes/$rid/native/$($file.Name)"
        FileVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion
      }
    }
  }

  $sb = [System.Text.StringBuilder]::new()
  [void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
  [void]$sb.AppendLine("  <FileList TargetFrameworkIdentifier=`".NETCoreApp`" TargetFrameworkVersion=`"10.0`" FrameworkName=`"$FrameworkName`" Name=`".NET Runtime`">")

  foreach ($entry in $managed | Sort-Object Name) {
    $tokenAttr = if ($entry.Token) { " PublicKeyToken=`"$($entry.Token)`"" } else { '' }
    [void]$sb.AppendLine("  <File Type=`"Managed`" Path=`"$($entry.Path)`" AssemblyName=`"$($entry.Name)`"$tokenAttr AssemblyVersion=`"$($entry.Version)`" FileVersion=`"$($entry.FileVer)`" />")
  }

  foreach ($entry in $natives | Sort-Object Path) {
    [void]$sb.AppendLine("  <File Type=`"Native`" Path=`"$($entry.Path)`" FileVersion=`"$($entry.FileVer)`" DropFromSingleFile=`"true`" />")
  }

  [void]$sb.AppendLine('</FileList>')
  Set-Content (Join-Path $data 'RuntimeList.xml') -Value $sb.ToString() -Encoding utf8

  # Empty lib/native markers keep NuGet happy about the package shape.
  '' | Set-Content (Join-Path $work "lib\$tfm\_._") -Encoding utf8

  $nuspec = @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$Id</id>
    <version>$version</version>
    <authors>local-offline-placeholder</authors>
    <description>Build-time placeholder generated offline. Not redistributed.</description>
    <license type="expression">MIT</license>
  </metadata>
</package>
"@
  Set-Content (Join-Path $work "$Id.nuspec") -Value $nuspec -Encoding utf8

  $nupkg = Join-Path $pkgRoot "$Id.$version.nupkg"
  Remove-Item $nupkg -Force -ErrorAction SilentlyContinue
  Compress-Archive -Path (Join-Path $work '*') -DestinationPath $nupkg -Force

  Write-Host ("{0,-52} managed={1,-4} native={2,-3} {3} KB" -f $Id, $managed.Count, $natives.Count, [math]::Round((Get-Item $nupkg).Length / 1KB, 1))
}

New-Item -ItemType Directory -Force -Path $pkgRoot | Out-Null

New-RuntimePack -Id "Microsoft.NETCore.App.Runtime.$rid" `
  -FrameworkName 'Microsoft.NETCore.App' `
  -SourceDir $shared `
  -ExtraNativeDirs @($fxr) `
  -IncludeNative

# The app does not reference WPF or ASP.NET Core, so empty framework lists are correct for them.
New-RuntimePack -Id "Microsoft.WindowsDesktop.App.Runtime.$rid" -FrameworkName 'Microsoft.WindowsDesktop.App' -SourceDir (Join-Path $workRoot 'empty')
New-RuntimePack -Id "Microsoft.AspNetCore.App.Runtime.$rid" -FrameworkName 'Microsoft.AspNetCore.App' -SourceDir (Join-Path $workRoot 'empty')
