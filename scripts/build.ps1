<#
.SYNOPSIS
  Tests KvmLink and builds it into publish\KvmLink (ready to copy to every PC).
.PARAMETER FrameworkDependent
  Smaller output, but every PC then needs the .NET 10 Desktop Runtime installed.
  Default is self-contained (no runtime needed).
.PARAMETER PortableDir
  Other folder for the portable KvmLink.exe, for when the one in publish\Portable is running.
.PARAMETER SkipTests
  Build only.
#>
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent,
    [switch]$SkipTests,
    [string]$PortableDir
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "publish\KvmLink"
$selfContained = if ($FrameworkDependent) { "false" } else { "true" }

if (-not $SkipTests) {
    dotnet test "$root\tests\KvmLink.Tests\KvmLink.Tests.csproj" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed" }
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }

foreach ($p in "KvmLink.Agent", "KvmLink.Service", "KvmLink.Tray") {
    Write-Host "Publishing $p ..." -ForegroundColor Cyan
    dotnet publish "$root\src\$p\$p.csproj" -c $Configuration -r $Runtime --self-contained $selfContained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none --nologo -v quiet -o $out
    if ($LASTEXITCODE -ne 0) { throw "Publishing $p failed" }
}

Write-Host "Publishing portable KvmLink.exe ..." -ForegroundColor Cyan
$portable = if ($PortableDir) { $PortableDir } else { Join-Path $root "publish\Portable" }
dotnet publish "$root\src\KvmLink.Portable\KvmLink.Portable.csproj" -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none --nologo -v quiet -o $portable
if ($LASTEXITCODE -ne 0) { throw "Publishing the portable version failed" }
Remove-Item "$portable\*.runtimeconfig.json" -ErrorAction SilentlyContinue   # leftovers; the exe contains everything

Copy-Item "$PSScriptRoot\install.ps1", "$PSScriptRoot\uninstall.ps1" $out

Write-Host "`nDone: $out" -ForegroundColor Green
Write-Host "Copy that folder to each PC and run install.ps1 as administrator."
Write-Host "Portable version (one file, no installation): $portable\KvmLink.exe"
