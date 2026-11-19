[CmdletBinding()]
param(
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root

$project = Join-Path $root 'Scaphe.csproj'
$artifacts = Join-Path $root 'artifacts'
$publishDir = Join-Path $artifacts 'publish\win-x64'
$portablePublishDir = Join-Path $artifacts 'portable'
$dist = Join-Path $root 'dist'
$portableDir = Join-Path $dist 'portable'

if (Test-Path -LiteralPath $dist) {
    Get-ChildItem -LiteralPath $dist -Filter 'Scaphe-Setup*.exe' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force
}

foreach ($path in @($publishDir, $portablePublishDir, $portableDir)) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
New-Item -ItemType Directory -Force -Path $publishDir, $portableDir | Out-Null

Write-Host "==> Publishing framework-dependent app (win-x64)"
& dotnet publish $project -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "==> Publishing portable single-file app"
& dotnet publish $project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $portablePublishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (portable) failed with exit code $LASTEXITCODE"
}
Copy-Item -LiteralPath (Join-Path $portablePublishDir 'Scaphe.exe') -Destination (Join-Path $portableDir 'Scaphe.exe') -Force

$installerPath = $null
if (-not $SkipInstaller) {
    $isccCandidates = @(
        $env:ISCC,
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files\Inno Setup 7\ISCC.exe',
        'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
    )
    $iscc = $isccCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $iscc) {
        throw 'Inno Setup compiler (ISCC.exe) not found. Install Inno Setup or set the ISCC environment variable.'
    }

    Write-Host "==> Compiling installer"
    & $iscc "/O$dist" (Join-Path $root 'installer\Scaphe.iss')
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    $installerPath = Join-Path $dist 'Scaphe-Setup.exe'
    if (-not (Test-Path -LiteralPath $installerPath)) {
        throw "Installer output not found: $installerPath"
    }
}

Write-Host ''
Write-Host 'Build completed'
Write-Host 'Runtime: framework-dependent (.NET 10 Desktop Runtime required)'
Write-Host "Install payload: $publishDir"
Write-Host "Portable exe: $(Join-Path $portableDir 'Scaphe.exe')"
if ($installerPath) {
    Write-Host "Installer: $installerPath"
}
