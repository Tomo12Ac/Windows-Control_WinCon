[CmdletBinding()]
param(
    [string] $DotNet,

    [ValidateSet('isolated', 'capture', 'input', 'desktop-live', 'desktop-text')]
    [string] $Mode = 'isolated',

    [switch] $LargeTransfer
)

$ErrorActionPreference = 'Stop'
$installation = Split-Path -Parent $PSScriptRoot
$toolchain = Join-Path $installation 'Work\Toolchain'
if (-not $DotNet) {
    $workspaceSdk = Join-Path $toolchain 'dotnet-10.0.404\dotnet.exe'
    $DotNet = if (Test-Path -LiteralPath $workspaceSdk) { $workspaceSdk } else { 'dotnet.exe' }
}

$dotnetEnvironment = @{
    DOTNET_CLI_HOME = Join-Path $toolchain 'cli'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK = 'true'
    NUGET_PACKAGES = Join-Path $toolchain 'nuget-packages'
    NUGET_HTTP_CACHE_PATH = Join-Path $toolchain 'nuget-http'
    NUGET_PLUGINS_CACHE_PATH = Join-Path $toolchain 'nuget-plugins'
    TEMP = Join-Path $toolchain 'temp'
    TMP = Join-Path $toolchain 'temp'
}
[void][IO.Directory]::CreateDirectory($dotnetEnvironment.TEMP)
$originalEnvironment = @{}
try {
    foreach ($name in $dotnetEnvironment.Keys) {
        $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $dotnetEnvironment[$name])
    }
    $artifacts = Join-Path $toolchain 'artifacts'
    if ($Mode -in @('desktop-live', 'desktop-text')) {
        if ($LargeTransfer) { throw 'LargeTransfer is only supported in isolated mode.' }
        $fixture = Join-Path $PSScriptRoot 'DeviceProbe\WinCon.DeviceProbe.csproj'
        & $DotNet build $fixture --artifacts-path $artifacts --nologo
        if ($LASTEXITCODE -ne 0) { throw "Desktop fixture build exited with code $LASTEXITCODE." }
        $fixtureExe = Join-Path $artifacts 'bin\WinCon.DeviceProbe\debug\WinCon.DeviceProbe.exe'
        $testProject = Join-Path $PSScriptRoot 'Foundation\WinCon.FoundationTests.csproj'
        $testArguments = @($installation, "--$Mode", $fixtureExe)
    } elseif ($Mode -eq 'isolated') {
        $testProject = Join-Path $PSScriptRoot 'Foundation\WinCon.FoundationTests.csproj'
        $testArguments = @($installation)
        if ($LargeTransfer) { $testArguments += '--large-transfer' }
    } else {
        if ($LargeTransfer) { throw 'LargeTransfer is only supported in isolated mode.' }
        $testProject = Join-Path $PSScriptRoot 'DeviceProbe\WinCon.DeviceProbe.csproj'
        $testArguments = if ($Mode -eq 'capture') { @('--capture') } else { @('--exercise') }
    }
    & $DotNet run --project $testProject --artifacts-path $artifacts -- @testArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Foundation tests exited with code $LASTEXITCODE."
    }
} finally {
    foreach ($name in $originalEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name])
    }
}
