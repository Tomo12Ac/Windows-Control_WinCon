#Requires -Version 7.5
# Offline packaging and rollback rehearsal. Does not start either host or register a task.
[CmdletBinding()]
param([string]$DotNet, [string]$OfflineSource)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$work = "$root\Work-V2"
$parent = "$work\ReleaseChecks"
$id = [guid]::NewGuid().ToString('N')
$run = "$parent\$id"
$target = "$run\candidate"
$original = "$run\original"
$saved = "$run\saved"
$restored = "$run\restored"
$sdk = "$root\Work\Toolchain\dotnet-10.0.404\dotnet.exe"
if ($DotNet) { $sdk = (Get-Command $DotNet).Source }
elseif (!(Test-Path -LiteralPath $sdk)) { $sdk = (Get-Command dotnet.exe).Source }
if (!$OfflineSource) { $OfflineSource = "$root\Work\Toolchain\nuget-packages" }
foreach ($dir in $work,$parent) {
    if ([IO.Directory]::CreateDirectory($dir).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked directory: $dir" }
}
$null = New-Item -Path $run -ItemType Directory -Force:$false
$settings = @{
    DOTNET_CLI_HOME="$work\cli"; DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'; DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK='true'
    NUGET_PACKAGES="$work\packages"; NUGET_HTTP_CACHE_PATH="$work\http-cache"; TEMP=$run; TMP=$run
}
$previous = @{}
function Publish-Fixture([string]$Project, [string]$Output, [string]$Name) {
    & $sdk publish $Project --nologo --disable-build-servers --artifacts-path "$run\obj-$Name" -c Release -r win-x64 --self-contained --source $OfflineSource -p:NuGetAudit=false -o $Output
    if ($LASTEXITCODE) { throw "Failed to publish $Name" }
}
. "$PSScriptRoot/FileInventory.ps1"
try {
    foreach ($key in $settings.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key,$settings[$key])
    }
    $tag = git -C $root rev-parse 'v1.0.0^{commit}'
    if ($LASTEXITCODE) { throw 'Missing V1 tag' }
    git -C $root archive --format=zip "--output=$run\source.zip" $tag Src/WinCon Config/WinCon.example.json LICENSE Licenses
    if ($LASTEXITCODE) { throw 'Unable to read tagged sources' }
    [IO.Compression.ZipFile]::ExtractToDirectory("$run\source.zip","$run\tag")
    Publish-Fixture "$run\tag\Src\WinCon\WinCon.csproj" "$original\Bin" 'v1'
    if ((Get-Item "$original\Bin\WinCon.dll").VersionInfo.ProductVersion -notlike '1.0.0*') { throw 'Wrong V1 version' }
    [void][IO.Directory]::CreateDirectory("$original\Config")
    [void][IO.Directory]::CreateDirectory("$original\Data\CommandOutput")
    Copy-Item -LiteralPath "$run\tag\LICENSE","$run\tag\Licenses" -Destination $original -Recurse
    Copy-Item -LiteralPath "$run\tag\Config\WinCon.example.json" -Destination "$original\Config"
    $sample = Get-Content -LiteralPath "$original\Config\WinCon.example.json" -Raw | ConvertFrom-Json
    $sample.request_count_limit = 3141
    [IO.File]::WriteAllText("$original\Config\WinCon.json",($sample | ConvertTo-Json))
    [IO.File]::WriteAllText("$original\Data\CommandOutput\sample.txt",$id)
    # Exercise V1's actual naming convention, including old binary and empty output.
    $job = [guid]::NewGuid().ToString('D')
    $stdout = "$original\Data\CommandOutput\$job-stdout.bin"
    $stderr = "$original\Data\CommandOutput\$job-stderr.bin"
    [IO.File]::WriteAllBytes($stdout,[byte[]](0,255,128,10,0,13))
    [IO.File]::WriteAllBytes($stderr,[byte[]]::new(0))
    foreach ($old in $stdout,$stderr) { [IO.File]::SetLastWriteTimeUtc($old,[datetime]::UtcNow.AddDays(-90)) }
    # No account IDs, live command results or production settings enter this fixture.
    [IO.File]::WriteAllText("$original\task.xml",'<Task><Actions><Exec><Command>Bin\WinCon.exe</Command></Exec></Actions></Task>')
    $hashes = @(Get-TreeHashes $original)
    Copy-Item -LiteralPath $original -Destination $saved -Recurse
    if (!(Test-SameFileInventory $hashes @(Get-TreeHashes $saved))) { throw 'Backup mismatch.' }

    Publish-Fixture "$root\Src\WinCon.V2\WinCon.V2.csproj" "$target\Bin" 'v2'
    [void][IO.Directory]::CreateDirectory("$target\Config")
    $template = Get-Content "$root\Config\WinCon.example.json" -Raw | ConvertFrom-Json
    if ($template.port -ne 18765) { throw 'Expected the approved release port.' }
    Copy-Item -LiteralPath "$root\Config\WinCon.example.json" -Destination "$target\Config"
    $exe = "$target\Bin\WinCon.exe"
    $dll = "$target\Bin\WinCon.dll"
    $stream = [IO.File]::OpenRead($exe)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.PEHeader.Subsystem -ne 'WindowsGui') { throw 'Not a Windows GUI executable.' }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
    $bytes = [IO.File]::ReadAllBytes($dll)
    $metadata = [Text.Encoding]::ASCII.GetString($bytes)
    if ((Get-Item -LiteralPath $dll).VersionInfo.ProductVersion -notlike '2.1.0*' -or
        $metadata -match 'ValidationHost|V21Checks|DevelopmentLayout|ScreenFixture|AppChecks|ProcessChecks|CheckArchiveObserver' -or
        [Text.Encoding]::Unicode.GetString($bytes) -match '--stage[1-9]' -or
        [Text.Encoding]::Unicode.GetString($bytes,1,$bytes.Length-1) -match '--stage[1-9]') {
        throw 'Unexpected application version or a validation-only entry point was included.'
    }
    foreach ($type in 'WinConFeatures','ListenerSupervisor','WindowsResumeNotification','WinConHttp','MutationHistory','ReservedCommandEndpoints','RecoverCompressionScratch','NoticeEndpoint','NoticeWindow','DisplayText','WindowsToast','ArchivePrompt','ToolWindow') {
        if (!$metadata.Contains($type)) { throw "Missing integrated component $type." }
    }
    foreach ($name in 'English','Japanese') {
        $path = "Src\WinCon.V2\Languages\$name.json"
        if ((Get-FileHash -LiteralPath "$root\$path").Hash -cne
            (Get-FileHash -LiteralPath "$target\Bin\Languages\$name.json").Hash) { throw "Language mismatch: $name" }
    }
    Write-Output 'PASS version 2.1.0, GUI host, integrated listener and features, port 18765 template, no stage flags'
    Copy-Item -LiteralPath "$root\LICENSE" -Destination $target
    Copy-Item -LiteralPath "$root\Licenses" -Destination $target -Recurse
    if (!(Test-SameFileInventory @(Get-TreeHashes "$root\Licenses") @(Get-TreeHashes "$target\Licenses"))) { throw 'License copy mismatch.' }
    $runtime = (Get-Content "$target\Bin\WinCon.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    $libraries = (Get-Content "$target\Bin\WinCon.deps.json" -Raw | ConvertFrom-Json -AsHashtable).libraries
    $notices = Get-Content "$target\Licenses\Attribution.md" -Raw
    $required = @('WinCon/2.1.0')
    foreach ($name in 'Microsoft.NETCore.App','Microsoft.AspNetCore.App','Microsoft.WindowsDesktop.App') {
        $version = ($runtime.includedFrameworks | Where-Object name -eq $name).version
        if (!$version -or !$notices.Contains($version) -or !(Test-Path "$target\Licenses\$name-LICENSE.txt") -or
            !(Get-ChildItem -Path "$target\Licenses\$name*THIRD-PARTY-NOTICES.txt")) { throw "Incomplete $name notices." }
        $required += "runtimepack.$name.Runtime.win-x64/$version"
    }
    foreach ($lib in 'FlaUI.Core/5.0.0','FlaUI.UIA3/5.0.0','Interop.UIAutomationClient/10.19041.0',
        'Serilog/4.4.2','Serilog.Sinks.File/8.0.0','System.Management/8.0.0') {
        $name,$version = $lib.Split('/')
        $notice = if ($name -like 'Serilog*') { "$name-Apache-2.0.txt" } else { "$name-$version-LICENSE.txt" }
        if (!$notices.Contains($name) -or !$notices.Contains($version) -or !(Test-Path "$target\Licenses\$notice")) {
            throw "Incomplete $lib attribution."
        }
        $required += $lib
    }
    if (Compare-Object $required @($libraries.Keys)) { throw 'Unexpected dependency set.' }
    $all = @(Get-ChildItem -LiteralPath $target -Recurse -Force -File)
    foreach ($item in $all) {
        $rel = [IO.Path]::GetRelativePath($target,$item.FullName)
        if ($rel -notmatch '^(Bin\\|Licenses\\|LICENSE$|Config\\WinCon\.example\.json$)' -or
            $rel -match '(^|\\)(Tests?|Work(-V2)?|Private|Logs|Data|startup-[0-9a-f]+|.*Fixture.*|.*Harness.*|7z\..*|WinCon(\.V2)?\.json)(\\|$)') {
            throw "Unexpected package entry: $rel"
        }
    }
    if ((git -C $root ls-files -- Work-V2 Bin-V2) -or $LASTEXITCODE) { throw 'Development data tracked or repository unavailable.' }
    Write-Output "PASS isolated self-contained V2 layout, $($all.Count) files, $($required.Count) components including WinCon, licenses, no fixture or user files"

    # Upgrade in a separate candidate tree. Preserve post-upgrade changes there on rollback.
    # Rehearse the upgrade with the actual standalone reader from the published V2.0.0.
    $v20 = '35ec47330ed29e854473dcbd15dbcf2c910b0cb5'
    $oldReader = "$run\V20Settings.cs"
    git -C $root cat-file blob "${v20}:Src/WinCon.V2/V2Settings.cs" > $oldReader
    if ($LASTEXITCODE) { throw 'Unable to read 2.0.0 settings source.' }
    & $sdk build "$PSScriptRoot\Layout\Layout.csproj" "-p:V20SettingsSource=$oldReader" --nologo --disable-build-servers -c Release --artifacts-path "$run\obj-probe" --source $OfflineSource -p:NuGetAudit=false -o "$run\probe"
    if ($LASTEXITCODE) { throw 'Unable to build settings probe.' }
    Copy-Item -LiteralPath "$original\Config\WinCon.json" -Destination "$target\Config"
    Copy-Item -LiteralPath "$original\Data","$original\task.xml" -Destination $target -Recurse
    & $sdk "$run\probe\Layout.dll" --release candidate
    if ($LASTEXITCODE) { throw 'Published V2 settings probe failed.' }
    foreach ($relative in 'task.xml','Config\WinCon.json') {
        if ((Get-FileHash -LiteralPath "$target\$relative").Hash -ne (Get-FileHash -LiteralPath "$saved\$relative").Hash) {
            throw "The upgrade modified $relative"
        }
    }
    $legacy = @(Get-TreeHashes "$saved\Data")
    if ($legacy.Count -ne 3 -or !(Test-SameFileInventory $legacy @(Get-TreeHashes "$target\Data"))) {
        throw 'V2 preparation changed, added or lost legacy outputs.'
    }
    Write-Output 'PASS V2 layout preparation and settings failure preserved all legacy names and bytes, including empty output'
    $later = "$target\Data\CommandOutput\after-upgrade.txt"
    [IO.File]::WriteAllText($later,"later-$id")
    Copy-Item -LiteralPath $saved -Destination $restored -Recurse
    & $sdk "$run\probe\Layout.dll" --release restored
    if ($LASTEXITCODE) { throw 'Restored V1 settings probe failed.' }
    if (!(Test-SameFileInventory $hashes @(Get-TreeHashes $restored)) -or
        !(Test-SameFileInventory $hashes @(Get-TreeHashes $saved)) -or [IO.File]::ReadAllText($later) -cne "later-$id") {
        throw 'Restored tree, backup or post-upgrade data changed.'
    }
    Write-Output "PASS V1 $tag restored after V2 settings failure, $($hashes.Count) SHA-256 matches, newer data retained separately"
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key]) }
    $actual = (Resolve-Path -LiteralPath $run).ProviderPath
    if ($actual -ne "$root\Work-V2\ReleaseChecks\$id" -or
        ((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $actual -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Unexpected rehearsal directory, left in place: $actual"
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
    if (Test-Path -LiteralPath $actual) { throw 'Rehearsal cleanup incomplete.' }
}
