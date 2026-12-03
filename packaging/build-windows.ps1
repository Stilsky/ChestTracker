$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$OutDir = Join-Path $Root "dist\win-x64"

dotnet publish (Join-Path $Root "windows\ChestTrackerWin.csproj") `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:PublishTrimmed=false `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o $OutDir

Write-Host ""
Write-Host "Built Windows executable: $(Join-Path $OutDir 'ChestTracker.exe')"
