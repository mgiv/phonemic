#requires -Version 5.1
<#
    Publish the Phonemic desktop dashboard and add it to the current user's
    Start Menu as "Phonemic".

    Usage:
        powershell -ExecutionPolicy Bypass -File dashboard\install.ps1
        powershell -ExecutionPolicy Bypass -File dashboard\install.ps1 -SkipShortcut

    The app is published self-contained so it runs without a separate .NET install.
#>
param(
    [string]$Configuration = 'Release',
    [switch]$SkipShortcut
)

$ErrorActionPreference = 'Stop'

$dashboard = $PSScriptRoot
$projectRoot = Split-Path $dashboard -Parent
$publishDir = Join-Path $dashboard 'dist\Phonemic'

$userDotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
$dotnet = if (Test-Path $userDotnet) { $userDotnet } else { 'dotnet' }

Write-Host "Publishing Phonemic dashboard to $publishDir ..."
$installedExe = Join-Path $publishDir 'Phonemic.exe'
$running = Get-Process -Name Phonemic -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq $installedExe }
if ($running) {
    throw "Phonemic is running. Quit it from the tray menu before updating, then run install.ps1 again."
}
$filter = Join-Path $dashboard 'Assets\PhonemicFilter64.dll'
if (-not (Test-Path $filter)) {
    Write-Host "Building the virtual camera filter..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $projectRoot 'native\build.ps1')
}
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

& $dotnet publish (Join-Path $dashboard 'Phonemic.Dashboard.csproj') `
    -c $Configuration -r win-x64 --self-contained true -o $publishDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exe = Join-Path $publishDir 'Phonemic.exe'
if (-not (Test-Path $exe)) {
    throw "Published application not found: $exe"
}

# The app cannot persist a private-key container itself, so create the pairing
# certificate here and let every launch reuse it. Without this the first start has
# to shell out to PowerShell to do the same thing.
$existing = Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq 'CN=Phonemic' -and $_.NotAfter -gt (Get-Date).AddDays(7) }
if (-not $existing) {
    $lanIps = [System.Net.Dns]::GetHostAddresses([System.Net.Dns]::GetHostName()) |
        Where-Object { $_.AddressFamily -eq 'InterNetwork' -and -not $_.IPAddressToString.StartsWith('127.') } |
        ForEach-Object { $_.IPAddressToString }

    $names = (@('DNS=Phonemic', 'DNS=localhost', 'IPAddress=127.0.0.1') +
        ($lanIps | ForEach-Object { "IPAddress=$_" })) -join '&'

    New-SelfSignedCertificate -Subject 'CN=Phonemic' `
        -CertStoreLocation Cert:\CurrentUser\My `
        -NotAfter (Get-Date).AddYears(2) `
        -TextExtension @("2.5.29.17={text}$names") | Out-Null

    Write-Host "Pairing certificate created for: $names"
}

if (-not $SkipShortcut) {
    $programs = [Environment]::GetFolderPath('Programs')
    $shortcutPath = Join-Path $programs 'Phonemic.lnk'

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $publishDir
    $shortcut.IconLocation = "$exe,0"
    $shortcut.Description = 'Phonemic - phone microphone and rear camera'
    $shortcut.WindowStyle = 1
    $shortcut.Save()

    Write-Host "Start Menu shortcut: $shortcutPath"
}

Write-Host ''
Write-Host "Done. Launch Phonemic from the Start Menu, or run:"
Write-Host "  `"$exe`""
