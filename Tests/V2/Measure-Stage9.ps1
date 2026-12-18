#Requires -Version 7.5
# Own one normal development host. Do not contact V1 or share another process's port.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Idle','Matched','Http','Startup')][string]$Mode,
    [ref]$RunFile)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Stage9Health.ps1"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = Join-Path $root 'Bin-V2'
$dir = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
$stamp = [guid]::NewGuid().ToString('N')
$metadata = Join-Path $dir "v2-$Mode-$stamp.json"
$exe = "$stage\Bin\WinCon.exe"
function Get-MeasurementListener {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object Port -eq 18767
}
function Wait-MeasurementTime([double]$Milliseconds) {
    $delay = $Milliseconds - $clock.Elapsed.TotalMilliseconds
    if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($delay)) }
    if ($clock.Elapsed.TotalMilliseconds -gt $Milliseconds + 5000) { throw 'Measurement schedule missed by over five seconds.' }
}
if (Get-MeasurementListener) { throw '18767 is in use. Do not attach to an existing process.' }
foreach ($path in $stage,"$stage\Bin",$dir) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected linked path: $path" }
}
$launch = [Diagnostics.ProcessStartInfo]::new($exe)
$launch.WorkingDirectory = "$stage\Bin"
$launch.CreateNoWindow = $true
$launch.UseShellExecute = $false
$launch.RedirectStandardInput = $launch.RedirectStandardOutput = $true
$hostMode = '--stage9'
$launch.ArgumentList.Add($hostMode)
$run = [ordered]@{
    mode = $Mode
    host_mode = $hostMode
    port = 18767
    build = (Get-Item -LiteralPath "$stage\Bin\WinCon.dll").VersionInfo.ProductVersion
    exe_sha256 = (Get-FileHash -LiteralPath $exe).Hash
    dll_sha256 = (Get-FileHash -LiteralPath "$stage\Bin\WinCon.dll").Hash
    common_config_sha256 = (Get-FileHash -LiteralPath "$stage\Config\WinCon.json").Hash
    v2_config_sha256 = (Get-FileHash -LiteralPath "$stage\Config\WinCon.V2.json").Hash
    logical_cpus = [Environment]::ProcessorCount
    started_utc = [DateTime]::UtcNow.ToString('o')
}
$server = $null
$sampler = $null
$outputDrain = $null
$startupDir = $null
$startupClient = $null
$infoBody = $null
try {
    if ($Mode -eq 'Startup') {
        $startupDir = (New-Item -ItemType Directory -Path "$dir\startup-$stamp" -Force:$false).FullName
        $handler = [Net.Http.HttpClientHandler]::new()
        $handler.UseProxy = $handler.AllowAutoRedirect = $false
        $startupClient = [Net.Http.HttpClient]::new($handler)
        $startupClient.Timeout = [TimeSpan]::FromSeconds(10)
        $infoBody = [Net.Http.StringContent]::new((@{op='info';path=$startupDir} | ConvertTo-Json -Compress),
            [Text.Encoding]::UTF8, 'application/json')
        $run.started_utc = [DateTime]::UtcNow.ToString('o')
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $server = [Diagnostics.Process]::Start($launch)
    $ready = $server.StandardOutput.ReadLineAsync()
    if (!$ready.Wait(15000) -or $ready.Result -ne 'READY') { throw 'V2 did not become ready.' }
    $run.ready_ms = $clock.Elapsed.TotalMilliseconds
    $run.ready_utc = [DateTime]::UtcNow.ToString('o')
    $outputDrain = $server.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $run.pid = $server.Id
    $listen = @(Get-MeasurementListener)
    if ($listen.Count -ne 1 -or $server.HasExited -or $server.MainModule.FileName -ne $exe -or
        "$($listen[0].Address)" -notmatch '^100\.(6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])\.') { throw 'Unexpected V2 listener.' }
    $origin = "http://$($listen[0].Address):18767/"
    if ($Mode -eq 'Startup') {
        # Record both elapsed time from launch and the two individual request times.
        $run.health_start_ms = $clock.Elapsed.TotalMilliseconds
        $healthText = $startupClient.GetStringAsync($origin + 'health').GetAwaiter().GetResult()
        $run.health_end_ms = $clock.Elapsed.TotalMilliseconds
        $health = $healthText | ConvertFrom-Json
        if ($health.ok -isnot [bool] -or !$health.ok -or !(Test-Stage9Health $health.data @('ui','system'))) {
            throw 'Unexpected startup health response.'
        }
        $run.info_start_ms = $clock.Elapsed.TotalMilliseconds
        $response = $startupClient.PostAsync($origin + 'file', $infoBody).GetAwaiter().GetResult()
        try {
            $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $run.info_end_ms = $clock.Elapsed.TotalMilliseconds
            $info = $text | ConvertFrom-Json
            if (!$response.IsSuccessStatusCode -or !$info.ok -or !$info.data.is_directory -or $info.data.path -ne $startupDir) {
                throw 'Unexpected first file info result.'
            }
        } finally { $response.Dispose() }
    }
    Write-Output "V2 $Mode PID=$($server.Id) READY=$($run.ready_ms) ms, $($run.ready_utc)"
    Write-Output $metadata
    [IO.File]::WriteAllText($metadata,($run | ConvertTo-Json -Depth 6))
    if ($Mode -eq 'Idle') {
        # No warmup, health probe or HTTP requests from this test.
        & "$PSScriptRoot\..\Measure-Resources.ps1" -ProcessId $server.Id -Minutes 60 | ForEach-Object {
            if ($_ -like '*.csv') { $run.resources = [IO.Path]::GetFileName($_) }
            Write-Output $_
        }
    } elseif ($Mode -eq 'Matched') {
        # V1 log on 2026-12-14 JST: listener 00:37:37.154, health 00:56:35.548.
        # CSV sample zero 01:00:23.124, first of 155 replies 01:01:47.707.
        $log = Get-ChildItem -LiteralPath "$stage\Logs" -File -Filter 'wincon-*.jsonl' |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        $listener = Get-Content -LiteralPath $log.FullName -Tail 5 | ConvertFrom-Json -DateKind String |
            Where-Object { $_.endpoint -eq 'listener' -and $_.ok } | Select-Object -Last 1
        if (!$listener -or [datetimeoffset]::Parse($listener.timestamp) -lt [datetimeoffset]::Parse($run.started_utc)) {
            throw 'Missing current V2 listener timestamp.'
        }
        $run.listener_utc = $listener.timestamp
        $run.listener_to_ready_ms = ([datetimeoffset]::Parse($run.ready_utc) - [datetimeoffset]::Parse($listener.timestamp)).TotalMilliseconds
        $listenerMs = $run.ready_ms - $run.listener_to_ready_ms
        $startAt = $listenerMs + 1365970
        $run.sample_offset_ms = 1365970
        $run.http_offset_ms = 84583
        Wait-MeasurementTime ($listenerMs + 1138394)
        $handler = [Net.Http.HttpClientHandler]::new()
        $handler.UseProxy = $handler.AllowAutoRedirect = $false
        $probe = [Net.Http.HttpClient]::new($handler)
        try {
            $probe.Timeout = [TimeSpan]::FromSeconds(10)
            $run.probe_utc = [DateTime]::UtcNow.ToString('o')
            $health = $probe.GetStringAsync($origin + 'health').GetAwaiter().GetResult() | ConvertFrom-Json
            if ($health.ok -isnot [bool] -or !$health.ok -or !(Test-Stage9Health $health.data @('ui','system'))) {
                throw 'Unexpected integrated host health response.'
            }
        } finally { $probe.Dispose() }
        Write-Output "Warmup complete $($run.probe_utc)"
        $sampler = Start-ThreadJob -ArgumentList $clock,$startAt,$server.Id,"$PSScriptRoot\..\Measure-Resources.ps1" -ScriptBlock {
            param($Watch,$TargetMs,$OwnerId,$ScriptPath)
            $ErrorActionPreference = 'Stop'
            $delay = $TargetMs - $Watch.Elapsed.TotalMilliseconds
            if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($delay)) }
            if ($Watch.Elapsed.TotalMilliseconds -gt $TargetMs + 5000) { throw 'Resource sampler started late.' }
            & $ScriptPath -ProcessId $OwnerId -Minutes 60
        }
        Wait-MeasurementTime ($startAt + 65000)
        if ($sampler.State -ne 'Running') { throw "Resource sampler state: $($sampler.State)" }
        $run.http = "http-v2-$stamp.csv"
        & "$PSScriptRoot\Measure-Http.ps1" -ProcessId $server.Id -Origin $origin -Stamp $stamp -Clock $clock -BeginMs ($startAt + 84583)
        Receive-Job -Job $sampler -Wait -ErrorAction Stop | ForEach-Object {
            if ($_ -like '*.csv') { $run.resources = [IO.Path]::GetFileName($_) }
            Write-Output $_
        }
        if ($sampler.State -ne 'Completed' -or !$run.resources) { throw 'No complete resource series.' }
    } elseif ($Mode -eq 'Http') {
        $run.http = "http-v2-$stamp.csv"
        & "$PSScriptRoot\Measure-Http.ps1" -ProcessId $server.Id -Origin $origin -Stamp $stamp
    }
    $run.observation_end_utc = [DateTime]::UtcNow.ToString('o')
    $owned = @(Get-NetTCPConnection -State Listen -LocalPort 18767 -OwningProcess $server.Id)
    if ($owned.Count -ne 1 -or $owned[0].LocalAddress -ne "$($listen[0].Address)") { throw 'Listener changed during measurement.' }
    if ($run.exe_sha256 -ne (Get-FileHash -LiteralPath $exe).Hash -or
        $run.dll_sha256 -ne (Get-FileHash -LiteralPath "$stage\Bin\WinCon.dll").Hash -or
        $run.common_config_sha256 -ne (Get-FileHash -LiteralPath "$stage\Config\WinCon.json").Hash -or
        $run.v2_config_sha256 -ne (Get-FileHash -LiteralPath "$stage\Config\WinCon.V2.json").Hash) {
        throw 'The measured build or its configuration changed during the run.'
    }
    # Completion means the series was collected. Invoke-Stage9Checks checks errors and warmups separately.
    $run.observation_complete = $true
} finally {
    if ($startupClient) { $startupClient.Dispose() }
    if ($infoBody) { $infoBody.Dispose() }
    if ($sampler) {
        if ($sampler.State -eq 'Running') { Stop-Job -Job $sampler }
        Remove-Job -Job $sampler
    }
    if ($server) {
        try {
            $server.StandardInput.Close()
            if (!$server.WaitForExit(20000) -or $server.ExitCode -ne 0 -or (Get-MeasurementListener)) {
                throw 'V2 measurement process did not exit normally.'
            }
            if ($outputDrain -and !$outputDrain.Wait(2000)) { throw 'The V2 output pipe did not close.' }
            $run.exited_utc = [DateTime]::UtcNow.ToString('o')
            $run.completed = $run.observation_complete -eq $true
            Write-Output "V2 $Mode PID=$($server.Id) exited, 18767 released."
        } finally {
            $server.Dispose()
            [IO.File]::WriteAllText($metadata,($run | ConvertTo-Json -Depth 6))
        }
    }
    if ($startupDir) { [IO.Directory]::Delete($startupDir, $false) }
}
if ($RunFile) { $RunFile.Value = $metadata }
