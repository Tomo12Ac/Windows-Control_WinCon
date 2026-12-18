#Requires -Version 7.5
# V2 counterpart of Tests/Measure-Baseline.ps1. Same file names, sizes, order, warmup and timing interval.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$ProcessId,
    [Parameter(Mandatory)][uri]$Origin,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{32}$')][string]$Stamp,
    [Diagnostics.Stopwatch]$Clock,
    [double]$BeginMs
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Stage9Health.ps1"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$target = Get-Process -Id $ProcessId
$listener = @(Get-NetTCPConnection -State Listen -LocalPort 18767 -OwningProcess $ProcessId)
if ($target.Path -ne "$root\Bin-V2\Bin\WinCon.exe" -or $listener.Count -ne 1 -or
    $Origin.AbsoluteUri -cne "http://$($listener[0].LocalAddress):18767/") { throw 'Expected the owned V2 listener.' }
$dir = Join-Path $root 'Work-V2\Measurements'
$fixture = Join-Path $dir "files-$Stamp"
$csv = Join-Path $dir "http-v2-$Stamp.csv"
$resources = Join-Path $dir "http-load-v2-$Stamp.csv"
foreach ($file in $fixture,$csv,$resources) {
    if (Test-Path -LiteralPath $file) { throw 'Measurement output already exists.' }
}
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.BaseAddress = $Origin
$client.Timeout = [TimeSpan]::FromSeconds(10)
$rows = [Collections.Generic.List[object]]::new()
$snapshots = [Collections.Generic.List[object]]::new()

function Save-HttpLoad([string]$Name, [string]$Point) {
    $target.Refresh()
    $snapshots.Add([pscustomobject]@{
        utc = [DateTime]::UtcNow.ToString('o')
        name = $Name
        point = $Point
        pid = $target.Id
        cpu_ms = $target.TotalProcessorTime.TotalMilliseconds
        private_bytes = $target.PrivateMemorySize64
        working_set_bytes = $target.WorkingSet64
        handles = $target.HandleCount
        threads = $target.Threads.Count
    })
}
function Measure-V2Read([string]$Name, [string]$Route, [hashtable]$Body) {
    $json = if ($Body) { ConvertTo-Json -Compress -InputObject $Body }
    for ($i = 0; $i -le 30; $i++) {
        if ($target.HasExited) { throw 'The measured process exited.' }
        if ($i -eq 1) { Save-HttpLoad $Name 'start' }
        if ($i -eq 16) { Save-HttpLoad $Name 'middle' }
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Route)
        $response = $null
        $length = 0
        $status = 0
        $issue = ''
        try {
            if ($Body) {
                $request.Method = [Net.Http.HttpMethod]::Post
                $request.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
            }
            $started = [DateTime]::UtcNow.ToString('o')
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $response = $client.SendAsync($request).GetAwaiter().GetResult()
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $watch.Stop()
            $status = [int]$response.StatusCode
            $length = $bytes.Length
            if ($status -ne 200) {
                $issue = if ($status -eq 409) { 'busy' } elseif ($status -eq 504) { 'timeout' } else { "http_$status" }
            } elseif ($Name -eq 'download') {
                if ($length -ne 1MB -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $digest) {
                    $issue = 'content_mismatch'
                }
            } else {
                $reply = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
                if ($reply.ok -isnot [bool] -or !$reply.ok) { $issue = 'unexpected_error' }
                switch ($Name) {
                    health { if (!(Test-Stage9Health $reply.data @('ui','system'))) { $issue = 'wrong_version' } }
                    info { if ($reply.data.path -ne $fixture -or !$reply.data.is_directory) { $issue = 'wrong_folder' } }
                    list { if ($reply.data.entries.Count -ne 100 -or $reply.data.entries[0].name -ne 'test-000.txt' -or
                        $reply.data.entries[-1].name -ne 'test-099.txt') { $issue = 'wrong_list' } }
                    read { if ($reply.data.text -cne $sample) { $issue = 'wrong_text' } }
                }
            }
        } catch [OperationCanceledException] {
            $watch.Stop()
            $issue = 'timeout'
        } catch [Net.Http.HttpRequestException] {
            $watch.Stop()
            $issue = 'connection_error'
        } catch {
            $watch.Stop()
            $issue = 'unexpected_result'
            throw
        } finally {
            $rows.Add([pscustomobject]@{
                name = $Name
                sample = $i
                utc = $started
                ms = $watch.Elapsed.TotalMilliseconds
                request_bytes = [long]$request.Content.Headers.ContentLength
                response_bytes = $length
                status = $status
                error = $issue
            })
            if ($response) { $response.Dispose() }
            $request.Dispose()
        }
    }
    Save-HttpLoad $Name 'end'
}
$owned = [Collections.Generic.List[string]]::new()
$created = $false
try {
    $null = New-Item -ItemType Directory -Path $fixture -Force:$false
    $created = $true
    $sample = 'a' * 4096
    for ($n = 0; $n -lt 100; $n++) {
        $file = Join-Path $fixture ('test-{0:D3}.txt' -f $n)
        $data = if ($n -eq 0) { 'b' * 1MB } else { $sample }
        [IO.File]::WriteAllText($file, $data, [Text.Encoding]::ASCII)
        $owned.Add($file)
    }
    $digest = (Get-FileHash -LiteralPath $owned[0] -Algorithm SHA256).Hash
    if ($Clock) {
        $delay = $BeginMs - $Clock.Elapsed.TotalMilliseconds
        if ($delay -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($delay)) }
        if ($Clock.Elapsed.TotalMilliseconds -gt $BeginMs + 5000) { throw 'HTTP test window missed.' }
    }
    Measure-V2Read health 'health'
    Measure-V2Read info 'file' @{op='info';path=$fixture}
    Measure-V2Read list 'file' @{op='list';path=$fixture}
    Measure-V2Read read 'file' @{op='read';path=$owned[1]}
    Measure-V2Read download ('file/download?path=' + [uri]::EscapeDataString($owned[0]))
} finally {
    $client.Dispose()
    if ($created) {
        foreach ($file in $owned) { [IO.File]::Delete($file) }
        [IO.Directory]::Delete($fixture,$false)
    }
    if ($rows.Count) { $rows | Export-Csv -LiteralPath $csv -NoClobber }
    if ($snapshots.Count) { $snapshots | Export-Csv -LiteralPath $resources -NoClobber }
}
Write-Output "HTTP samples (including warmups): $($rows.Count), errors: $($rows.Where({ $_.error }).Count)"
Write-Output $csv
