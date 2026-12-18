[CmdletBinding()]
param([string] $DotNet)

$ErrorActionPreference = 'Stop'
$toolchain = Join-Path $PSScriptRoot 'Work\Toolchain'
if (-not $DotNet) {
    $workspaceSdk = Join-Path $toolchain 'dotnet-10.0.404\dotnet.exe'
    $DotNet = if (Test-Path -LiteralPath $workspaceSdk) { $workspaceSdk } else { 'dotnet.exe' }
}
# v2 branch: never publish into the running V1 installation.
$build = Join-Path $PSScriptRoot 'Tests\V2\Invoke-Stage1Build.ps1'
$source = Join-Path $toolchain 'nuget-packages'
if (Test-Path -LiteralPath $source -PathType Container) {
    & $build -DotNet $DotNet -Target Host -OfflineSource $source
} else {
    & $build -DotNet $DotNet -Target Host
}
