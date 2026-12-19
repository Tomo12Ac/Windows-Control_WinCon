#Requires -Version 7.5
# Build the test host, then exit before opening a listener or creating live settings.
[CmdletBinding()]
param([string]$DotNet, [string]$OfflineSource, [switch]$ShowNotices, [switch]$CheckDialog)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$tools = Join-Path $root 'Work\Toolchain'
if (!$DotNet) {
    $sdk = Join-Path $tools 'dotnet-10.0.404\dotnet.exe'
    $DotNet = if (Test-Path -LiteralPath $sdk) { $sdk } else { 'dotnet.exe' }
}
if (!$OfflineSource -and (Test-Path -LiteralPath "$tools\nuget-packages")) {
    $OfflineSource = "$tools\nuget-packages"
}
& "$root\Tests\V2\Test-ResponseContracts.ps1"
& "$root\Tests\V2\Invoke-Stage1Build.ps1" -Target Host -DotNet $DotNet -OfflineSource $OfflineSource
$hostExe = Join-Path $root 'Bin-V2\Bin\WinCon.exe'
if ((Get-Item -LiteralPath $hostExe).VersionInfo.ProductVersion -notlike '2.1.0*') {
    throw 'Unexpected validation host version.'
}
$before = [Environment]::GetEnvironmentVariable('TEMP')
$beforeTmp = [Environment]::GetEnvironmentVariable('TMP')
try {
    $env:TEMP = Join-Path $root 'Work-V2\build-temp'
    $env:TMP = $env:TEMP
    & $hostExe --v21-checks
    if ($LASTEXITCODE -ne 0) { throw "V2.1 checks failed ($LASTEXITCODE)." }
    if ($CheckDialog) {
        & $hostExe --v21-prompt-check
        if ($LASTEXITCODE -ne 0) { throw "Archive dialog check failed ($LASTEXITCODE)." }
    }
    if ($ShowNotices) {
        & $hostExe --v21-visible
        if ($LASTEXITCODE -ne 0) { throw "Visible V2.1 checks failed ($LASTEXITCODE)." }
    }
} finally {
    [Environment]::SetEnvironmentVariable('TEMP', $before)
    [Environment]::SetEnvironmentVariable('TMP', $beforeTmp)
}
