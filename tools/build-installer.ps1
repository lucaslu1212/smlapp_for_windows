# Build the classroom device installer.
#
#   1. dotnet publish the app as a normal folder (NOT single-file)
#   2. copy core/ (mihomo kernel) into the payload
#   3. zip the payload
#   4. build the installer with the payload embedded -> dist\SmlApp-Setup.exe
#
# Usage:  powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
#         add -SkipPublish to rebuild only the installer from an existing payload.

param(
    [string]$Configuration = "Release",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

$root              = Split-Path -Parent $PSScriptRoot
$appProject        = Join-Path $root "src\SmlApp\SmlApp.csproj"
$installerProject  = Join-Path $root "src\SmlInstaller\SmlInstaller.csproj"
$payloadDir        = Join-Path $root "build\payload"
$payloadZip        = Join-Path $root "build\payload.zip"
$distDir           = Join-Path $root "dist"
$coreSource        = Join-Path $root "core"

function Assert-LastExitCode([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "$step failed (exit $LASTEXITCODE)" }
}

if (-not $SkipPublish) {
    Write-Host "[1/5] publish app folder (self-contained, multi-file)..."
    if (Test-Path $payloadDir) { Remove-Item $payloadDir -Recurse -Force }
    New-Item -ItemType Directory -Path $payloadDir | Out-Null

    dotnet publish $appProject -c $Configuration -r win-x64 --self-contained true -o $payloadDir --nologo
    Assert-LastExitCode "app publish"
}

if (-not (Test-Path (Join-Path $payloadDir "SmlApp.exe"))) {
    throw "payload folder missing SmlApp.exe - run without -SkipPublish first"
}

Write-Host "[2/5] copy mihomo kernel (core)..."
$coreTarget = Join-Path $payloadDir "core"
if (Test-Path $coreTarget) { Remove-Item $coreTarget -Recurse -Force }
Copy-Item $coreSource $coreTarget -Recurse -Force

Write-Host "[3/5] trim pdb and compress payload..."
Get-ChildItem $payloadDir -Recurse -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Compress-Archive -Path (Join-Path $payloadDir "*") -DestinationPath $payloadZip -CompressionLevel Optimal -Force

Write-Host "[4/5] build installer..."
if (-not (Test-Path $distDir)) { New-Item -ItemType Directory -Path $distDir | Out-Null }
Get-ChildItem $distDir -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Extension -eq ".exe" -or $_.Extension -eq ".pdb" } |
    Remove-Item -Force

dotnet publish $installerProject -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PayloadZip=$payloadZip `
    -o $distDir --nologo
Assert-LastExitCode "installer publish"

# publish regenerates pdb symbols; keep dist clean
Get-ChildItem $distDir -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "[5/5] done."
Get-ChildItem $distDir | Format-Table Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } } -AutoSize

Write-Host ""
Write-Host "Installer: $(Join-Path $distDir 'SmlApp-Setup.exe')"
Write-Host "Uninstall: Control Panel -> Apps, or run installed SmlApp.exe --uninstall (teacher authorization required)."
