[CmdletBinding()]
param([string] $DotNet)

$ErrorActionPreference = 'Stop'
$toolchain = Join-Path $PSScriptRoot 'Work\Toolchain'
if (-not $DotNet) {
    $workspaceSdk = Join-Path $toolchain 'dotnet-10.0.404\dotnet.exe'
    $DotNet = if (Test-Path -LiteralPath $workspaceSdk) { $workspaceSdk } else { 'dotnet.exe' }
}
$settings = @{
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
[void][IO.Directory]::CreateDirectory($settings.TEMP)
$previous = @{}
try {
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $settings[$name])
    }
    $project = Join-Path $PSScriptRoot 'Src\WinCon\WinCon.csproj'
    $artifacts = Join-Path $toolchain 'artifacts'
    $destination = Join-Path $PSScriptRoot 'Bin'
    & $DotNet publish $project --nologo --artifacts-path $artifacts --configuration Release --runtime win-x64 --self-contained --output $destination
    if ($LASTEXITCODE -ne 0) {
        throw "WinCon publish exited with code $LASTEXITCODE."
    }
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name])
    }
}
