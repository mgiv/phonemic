$ErrorActionPreference = 'Stop'

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "Visual Studio Build Tools not found (vswhere missing)."
}

$install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $install) {
    throw "Visual Studio Build Tools with the C++ toolset not found."
}

$msbuild = Join-Path $install 'MSBuild\Current\Bin\MSBuild.exe'
$project = Join-Path $PSScriptRoot 'filter\PhonemicFilter.vcxproj'

Write-Host "Building $project"
& $msbuild $project /m /nologo /v:m /p:Configuration=Release /p:Platform=x64
if ($LASTEXITCODE -ne 0) {
    throw "MSBuild failed with exit code $LASTEXITCODE"
}

$dll = Join-Path $PSScriptRoot '..\dashboard\Assets\PhonemicFilter64.dll'
if (-not (Test-Path $dll)) {
    throw "Build succeeded but $dll is missing."
}

$item = Get-Item $dll
Write-Host ("Built {0} ({1:N0} bytes)" -f $item.FullName, $item.Length)
Remove-Item (Join-Path $PSScriptRoot '..\dashboard\Assets\PhonemicFilter64.lib') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $PSScriptRoot '..\dashboard\Assets\PhonemicFilter64.exp') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $PSScriptRoot '..\dashboard\Assets\PhonemicFilter64.pdb') -ErrorAction SilentlyContinue
