#Requires -Version 7.0
# Only use the local installation's WinCon listener. HTTP payload bytes exclude headers and transport.
[CmdletBinding()]
param([ValidateRange(1,1000)][int] $Count = 30)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$target = @(Get-Process -Name WinCon | Where-Object Path -eq "$root\Bin\WinCon.exe")
if ($target.Count -ne 1) { throw 'Expected a single local V1 instance.' }
$port = 18765
$listener = @(Get-NetTCPConnection -State Listen -LocalPort $port -OwningProcess $target[0].Id)
if ($listener.Count -ne 1 -or $listener[0].LocalAddress -notmatch '^100\.(6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])\.') {
    throw 'Expected one local V1 Tailscale listener.'
}
$base = "http://$($listener[0].LocalAddress):$port/"
$dir = Join-Path $root 'Work-V2\Measurements'
$id = [guid]::NewGuid().ToString('N')
$fixture = Join-Path $dir "files-$id"
$csv = Join-Path $dir "http-$id.csv"
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.BaseAddress = $base
$client.Timeout = [TimeSpan]::FromSeconds(10)
$rows = [Collections.Generic.List[object]]::new()

function Measure-WinConRead {
    param([string] $Name, [string] $Route, [hashtable] $Body)
    $json = if ($Body) { ConvertTo-Json -Compress -InputObject $Body }
    for ($i = 0; $i -le $Count; $i++) {
        if ($target[0].HasExited) { throw 'V1 exited during measurement.' }
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Route)
        $response = $null
        try {
            if ($Body) {
                $request.Method = [Net.Http.HttpMethod]::Post
                $request.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
            }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $response = $client.SendAsync($request).GetAwaiter().GetResult()
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $clock.Stop()
            if ([int]$response.StatusCode -ne 200) { throw "$Name failed: HTTP $([int]$response.StatusCode)" }
            if ($Name -eq 'download') {
                if ($bytes.Length -ne 1MB -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ne $digest) {
                    throw 'Fixture bytes differ.'
                }
            } else {
                $reply = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
                if ($reply.ok -ne $true) { throw "Failed $Name" }
                switch ($Name) {
                    health {
                        if ($reply.data.version -ne '1.0.0') { throw 'Unexpected V1 version.' }
                    }
                    list { if ($reply.data.entries.Count -ne 100) { throw 'Unexpected entry count.' } }
                    read { if ($reply.data.text -cne $sample) { throw 'Text differs.' } }
                    info { if ($reply.data.path -ne $fixture) { throw 'Unexpected path.' } }
                }
            }
            if ($i -ne 0) {
                $rows.Add([pscustomobject]@{
                    name = $Name
                    sample = $i
                    ms = $clock.Elapsed.TotalMilliseconds
                    request_bytes = [long]$request.Content.Headers.ContentLength
                    response_bytes = $bytes.Length
                })
            }
        } finally {
            if ($response) { $response.Dispose() }
            $request.Dispose()
        }
    }
}

$owned = [Collections.Generic.List[string]]::new()
try {
    $null = New-Item -ItemType Directory -Path $fixture -Force:$false
    $sample = 'a' * 4096
    for ($n = 0; $n -lt 100; $n++) {
        $file = Join-Path $fixture ('test-{0:D3}.txt' -f $n)
        $data = if ($n -eq 0) { 'b' * 1MB } else { $sample }
        [IO.File]::WriteAllText($file, $data, [Text.Encoding]::ASCII)
        $owned.Add($file)
    }
    $digest = (Get-FileHash -LiteralPath $owned[0] -Algorithm SHA256).Hash
    Measure-WinConRead health 'health'
    Measure-WinConRead info 'file' @{ op = 'info'; path = $fixture }
    Measure-WinConRead list 'file' @{ op = 'list'; path = $fixture }
    Measure-WinConRead read 'file' @{ op = 'read'; path = $owned[1] }
    Measure-WinConRead download ('file/download?path=' + [uri]::EscapeDataString($owned[0]))
    $rows | Export-Csv -LiteralPath $csv
    Write-Output $csv
    foreach ($group in $rows | Group-Object name) {
        $ordered = @($group.Group.ms | Sort-Object)
        $stats = $ordered | Measure-Object -Average -Maximum
        [pscustomobject]@{
            name = $group.Name
            count = $group.Count
            mean_ms = [math]::Round($stats.Average,3)
            median_ms = [math]::Round(($ordered[[math]::Floor(($Count-1)/2)] + $ordered[[math]::Floor($Count/2)])/2,3)
            p95_ms = $ordered[[math]::Ceiling($Count*0.95)-1]
            max_ms = $stats.Maximum
            request_bytes = ($group.Group.request_bytes | Measure-Object -Average).Average
            response_bytes = [math]::Round(($group.Group.response_bytes | Measure-Object -Average).Average,1)
        }
    }
} finally {
    $client.Dispose()
    foreach ($file in $owned) { [IO.File]::Delete($file) }
    if ($owned.Count -gt 0) { [IO.Directory]::Delete($fixture, $false) }
}
