$ErrorActionPreference = 'Stop'

$rootDir = Split-Path -Parent $PSScriptRoot
$appDir = Join-Path $rootDir 'app'
$installerDir = Join-Path $rootDir 'installer'
$releaseDir = $PSScriptRoot
$msbuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'

if (-not (Test-Path $msbuild)) {
    throw "MSBuild not found at $msbuild"
}

Write-Host '1/3 Building LegionFanControl.exe...'
& (Join-Path $appDir 'build.ps1')

Write-Host '2/3 Building LegionFanControl-Setup.exe...'
$installerProj = Join-Path $installerDir 'LegionFanControlSetup.csproj'
& $msbuild $installerProj /t:Rebuild /p:Configuration=Release /p:Platform=x64 /nologo /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "Installer build failed with exit code $LASTEXITCODE"
}

$setupSrc = Join-Path $installerDir 'bin\Release\LegionFanControl-Setup.exe'
$setupDst = Join-Path $releaseDir 'LegionFanControl-Setup.exe'
Copy-Item $setupSrc $setupDst -Force

Write-Host '3/3 Creating LegionFanControl-Portable.zip...'
$stagingRoot = Join-Path $env:TEMP ('lfc_portable_' + [guid]::NewGuid().ToString('N'))
$stagingApp = Join-Path $stagingRoot 'LegionFanControl'
New-Item -ItemType Directory -Path $stagingApp -Force | Out-Null
try {
    Copy-Item (Join-Path $appDir 'LegionFanControl.exe') (Join-Path $stagingApp 'LegionFanControl.exe') -Force
    $readme = @"
Legion Fan Control v1.0.0 (Portable)
====================================

How to run:
1. Extract this entire folder anywhere you like (e.g. Desktop, Tools, USB drive).
2. Double-click LegionFanControl.exe and accept the Windows Administrator (UAC) prompt.

Notes:
- Portable mode saves your settings and custom fan profiles in config.json right next to LegionFanControl.exe.
- To launch automatically at Windows logon without a UAC prompt, open the "Settings & Startup" tab inside the app and click "Enable Start with Windows".
- To install permanently into Program Files with Start Menu shortcuts and an Uninstaller in Windows Settings, run LegionFanControl-Setup.exe instead.
"@
    [System.IO.File]::WriteAllText((Join-Path $stagingApp 'README.txt'), $readme, [System.Text.Encoding]::UTF8)

    $zipPath = Join-Path $releaseDir 'LegionFanControl-Portable.zip'
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $fs = [System.IO.File]::Create($zipPath)
    try {
        $archive = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $stagingApp 'LegionFanControl.exe'), 'LegionFanControl/LegionFanControl.exe', [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $stagingApp 'README.txt'), 'LegionFanControl/README.txt', [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        } finally {
            $archive.Dispose()
        }
    } finally {
        $fs.Dispose()
    }
} finally {
    Remove-Item $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host 'Release artifacts created:'
Get-Item (Join-Path $releaseDir 'LegionFanControl-Setup.exe'), (Join-Path $releaseDir 'LegionFanControl-Portable.zip') | Select-Object Name, Length, FullName
