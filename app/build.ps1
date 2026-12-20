$ErrorActionPreference = 'Stop'

$msbuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
if (-not (Test-Path $msbuild)) {
    throw "MSBuild not found at $msbuild"
}

$proj = Join-Path $PSScriptRoot 'LegionFanControl.csproj'
& $msbuild $proj /t:Rebuild /p:Configuration=Release /p:Platform=x64 /nologo /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

$builtExe = Join-Path $PSScriptRoot 'bin\Release\LegionFanControl.exe'
$outExe = Join-Path $PSScriptRoot 'LegionFanControl.exe'
Copy-Item $builtExe $outExe -Force

Write-Host "Built standalone app: $outExe"
