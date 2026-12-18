#Requires -Version 7.4
# Keep build state, SDK caches and test fixtures away from the running installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('TaggedSettings','Layout','ListenerChecks','Host','AppFixture','ProcessFixture','ProcessHarness','ScreenHarness')][string] $Target,
    [string] $DotNet,
    [string] $OfflineSource
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$work = Join-Path $root 'Work-V2'
$output = Join-Path $root 'Bin-V2'
foreach ($path in @($work, $output)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing linked development directory: $path"
    }
}
if (-not $DotNet) { $DotNet = 'dotnet.exe' }
$envValues = @{
    DOTNET_CLI_HOME = "$work\cli"
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK = 'true'
    NUGET_PACKAGES = "$work\packages"
    NUGET_HTTP_CACHE_PATH = "$work\http-cache"
    NUGET_PLUGINS_CACHE_PATH = "$work\plugins-cache"
    TEMP = "$work\build-temp"
    TMP = "$work\build-temp"
}
$previous = @{}
$options = @('--nologo','--disable-build-servers','--artifacts-path',"$work\artifacts",'-c','Release')
if ($OfflineSource) { $options += @('--source',$OfflineSource,'-p:NuGetAudit=false') }
[void][IO.Directory]::CreateDirectory($envValues.TEMP)
try {
    foreach ($name in $envValues.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $envValues[$name])
    }
    if ($Target -eq 'TaggedSettings') {
        $fixture = Join-Path $work ("settings-" + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory("$fixture\Config")
        foreach ($path in 'Src/WinCon/WinConSettings.cs','Config/WinCon.example.json') {
            $blob = git -C $root rev-parse "v1.0.0:$path"
            if ($LASTEXITCODE) { throw "Missing tagged file $path" }
            $file = if ($path.StartsWith('Config/')) { "$fixture\Config\WinCon.example.json" } else { "$fixture\WinConSettings.cs" }
            git -C $root cat-file blob $blob > $file
            if ($LASTEXITCODE -or (git -C $root hash-object --no-filters -- $file) -ne $blob) { throw "Blob mismatch for $path" }
            Write-Output "Verified v1.0.0 $path $blob"
        }
        & $DotNet build "$PSScriptRoot\TaggedSettings\TaggedSettings.csproj" @options "-p:TaggedSettingsSource=$fixture\WinConSettings.cs" -o "$fixture\test"
        if ($LASTEXITCODE) { throw 'Settings probe build failed.' }
        & $DotNet "$fixture\test\TaggedSettings.dll" $fixture
        if ($LASTEXITCODE) { throw 'Settings probe failed.' }
    } elseif ($Target -in 'ProcessHarness','ScreenHarness') {
        $harness = "$work\$Target\Bin-V2"
        $flag = if ($Target -eq 'ScreenHarness') { '-p:Stage4Tests=true' } else { '-p:Stage3Tests=true' }
        foreach ($dir in "$work\$Target",$harness,"$harness\Config","$harness\Bin") {
            if ([IO.Directory]::CreateDirectory($dir).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked test directory' }
        }
        Copy-Item -LiteralPath "$output\Config\WinCon.example.json" -Destination "$harness\Config" -Force
        & $DotNet publish "$root\Src\WinCon.V2\WinCon.V2.csproj" @options $flag -r win-x64 --self-contained -o "$harness\Bin"
        if ($LASTEXITCODE) { throw 'Test-only host build failed.' }
    } elseif ($Target -eq 'ProcessFixture') {
        & $DotNet publish "$PSScriptRoot\ProcessFixture\WinConStage3Fixture.csproj" @options -r win-x64 --self-contained -o "$work\ProcessFixture"
        if ($LASTEXITCODE) { throw 'Process fixture build failed.' }
    } elseif ($Target -eq 'AppFixture') {
        & $DotNet publish "$PSScriptRoot\AppFixture\WinConStage2Fixture.csproj" @options -r win-x64 --self-contained -o "$work\AppFixture"
        if ($LASTEXITCODE) { throw 'App fixture build failed.' }
    } elseif ($Target -eq 'ListenerChecks') {
        $fixture = "$work\ListenerChecks"
        & $DotNet build "$root\Tests\Foundation\WinCon.FoundationTests.csproj" @options -o $fixture
        if ($LASTEXITCODE) { throw 'Foundation listener check build failed.' }
        & $DotNet "$fixture\WinCon.FoundationTests.dll" --listener-checks
        if ($LASTEXITCODE) { throw 'Listener rebind checks failed.' }
    } elseif ($Target -eq 'Layout') {
        $fixture = Join-Path $work ("layout-" + [guid]::NewGuid().ToString('N') + '\Bin-V2')
        & $DotNet build "$PSScriptRoot\Layout\Layout.csproj" @options -o "$fixture\Bin"
        if ($LASTEXITCODE) { throw 'Layout probe build failed.' }
        & $DotNet "$fixture\Bin\Layout.dll" $fixture
        if ($LASTEXITCODE) { throw 'Layout probe failed.' }
    } else {
        foreach ($name in 'Bin','Config','Work','Data','Logs') {
            $path = Join-Path $output $name
            if ([IO.Directory]::CreateDirectory($path).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing a linked host directory: $name"
            }
        }
        $template = Get-Content -LiteralPath "$root\Config\WinCon.example.json" -Raw | ConvertFrom-Json
        $template.port = 18767
        $example = "$output\Config\WinCon.example.json"
        if ((Test-Path -LiteralPath $example) -and (Get-Item -LiteralPath $example).LinkType) {
            throw 'Refusing a linked development template.'
        }
        $template | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $example -Encoding utf8
        & $DotNet publish "$root\Src\WinCon.V2\WinCon.V2.csproj" @options -p:WinConValidation=true -r win-x64 --self-contained -o "$output\Bin"
        if ($LASTEXITCODE) { throw 'Development host build failed.' }
    }
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
}
