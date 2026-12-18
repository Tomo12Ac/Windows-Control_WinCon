# Test-Process.ps1 -MeasureTiming uses two isolated processes in the idle state, with no visible windows.
if (!$MeasureTiming -or !$http -or !$server -or !$fixture -or !$fixture2 -or $http.BaseAddress.Port -ne 18767) {
    throw 'Use Test-Process.ps1 -MeasureTiming'
}
$save = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
$csv = Join-Path $save ('process-v2-' + [guid]::NewGuid().ToString('N') + '.csv')
$measurements = [Collections.Generic.List[object]]::new()
function Measure-ProcessRequest([string]$Kind,[string]$Metric) {
    $name = "$Kind-$Metric"
    $uri = '/process'
    $json = $null
    if ($Kind -eq 'app') {
        $uri = '/app'
        $request = @{op=$Metric}
        if ($Metric -eq 'status') { $request.process_id = $fixture.Id }
        $json = $request | ConvertTo-Json -Compress
    } else {
        $query = @()
        if ($Kind -eq 'pid') { $query += "process_id=$($fixture2.Id)" }
        if ($Metric -ne 'all') { $query += "metrics=$Metric" }
        if ($query.Count) { $uri += '?' + ($query -join '&') }
    }
    $previous = [DateTimeOffset]::MinValue
    for ($i=0; $i -le 30; $i++) {
        $req = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$uri)
        if ($json) {
            $req.Method = [Net.Http.HttpMethod]::Post
            $req.Content = [Net.Http.StringContent]::new($json,[Text.Encoding]::UTF8,'application/json')
        }
        $reply = $null
        $errorCode = ''
        $interval = 0
        $gpuAvailable = $null
        $selected = $sampledAt = $null
        $bytes = 0
        $requestBytes = [long]$req.Content.Headers.ContentLength
        try {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $reply = $http.SendAsync($req).GetAwaiter().GetResult()
            $payload = $reply.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $timer.Stop()
            $bytes = $payload.Length
            $body = [Text.Encoding]::UTF8.GetString($payload) | ConvertFrom-Json -DateKind String
            if (!$reply.IsSuccessStatusCode -or !$body.ok) {
                $errorCode = if ($body.error.code) { $body.error.code } else { 'unexpected_reply' }
                continue
            }
            $data = $body.data
            if ($Kind -eq 'app') {
                if ($Metric -eq 'status') {
                    Assert-Stage3 ($data.process_id -eq $fixture.Id -and $data.windows.Count -eq 0) 'Unexpected app target'
                } else {
                    Assert-Stage3 ($null -ne $data.apps -and $data.apps.Count -eq 0) 'Expected no visible windows'
                }
                continue
            }
            $sampledAt = $data.sampled_at
            $at = [DateTimeOffset]::Parse($sampledAt)
            Assert-Stage3 ($at -gt $previous) 'Repeated process timestamp'
            $previous = $at
            $interval = $data.sample_interval_ms
            $expected = if ($Kind -eq 'pid') { 1 } else { 2 }
            $ids = @($data.processes.process_id)
            Assert-Stage3 ($data.total_count -eq $expected -and $ids.Count -eq $expected -and
                $fixture2.Id -in $ids -and ($expected -eq 1 -or $fixture.Id -in $ids)) 'Unexpected process result'
            $selected = $data.processes | Where-Object process_id -eq $fixture2.Id
            $wantsMemory = $Metric -in 'memory','all'
            $wantsCpu = $Metric -in 'cpu','all'
            $wantsGpu = $Metric -in 'gpu','all'
            Assert-Stage3 (($Metric -eq 'memory' -and $interval -eq 0) -or ($Metric -ne 'memory' -and $interval -gt 0)) 'Invalid sample interval'
            foreach ($point in $data.processes) {
                Assert-Stage3 (($null -ne $point.cpu_percent) -eq $wantsCpu -and
                    ($null -ne $point.private_bytes) -eq $wantsMemory -and
                    ($null -ne $point.working_set_bytes) -eq $wantsMemory) 'Wrong metric selection'
                if ($wantsMemory) { Assert-Stage3 ($point.private_bytes -gt 0 -and $point.working_set_bytes -gt 0) 'Invalid memory reading' }
                if ($wantsCpu) { Assert-Stage3 ($point.cpu_percent -ge 0 -and $point.cpu_percent -le 100) 'Invalid CPU reading' }
                if ($null -ne $point.gpu_percent) {
                    Assert-Stage3 ($wantsGpu -and $point.gpu_percent -ge 0 -and $point.gpu_percent -le 100 -and
                        $point.gpu_id -and $point.gpu_engine) 'Unexpected GPU reading'
                }
            }
            if ($wantsGpu) { $gpuAvailable = $null -ne $selected.gpu_percent }
        } catch [OperationCanceledException] {
            $errorCode = 'timeout'
        } catch [Net.Http.HttpRequestException] {
            $errorCode = 'transport'
        } catch {
            $errorCode = 'unexpected_result'
            throw
        } finally {
            $timer.Stop()
            if ($reply) { $reply.Dispose() }
            $req.Dispose()
            $server.Refresh()
            $measurements.Add([pscustomobject]@{
                name=$name; sample=$i; ms=$timer.Elapsed.TotalMilliseconds; sample_interval_ms=$interval
                request_bytes=$requestBytes; response_bytes=$bytes; error=$errorCode
                sampled_at=$sampledAt; target_pid=$selected.process_id; target_cpu_percent=$selected.cpu_percent
                gpu_available=$gpuAvailable; target_gpu_percent=$selected.gpu_percent
                target_private_bytes=$selected.private_bytes; target_working_set_bytes=$selected.working_set_bytes
                cpu_ms=$server.TotalProcessorTime.TotalMilliseconds; private_bytes=$server.PrivateMemorySize64
                working_set_bytes=$server.WorkingSet64; handles=$server.HandleCount; threads=$server.Threads.Count
            })
        }
    }
    $valid = @($measurements | Where-Object { $_.name -eq $name -and $_.sample -gt 0 -and !$_.error })
    if ($valid.Count -ne 30) { throw "Incomplete $name measurement. See $csv" }
    $ms = @($valid.ms | Sort-Object)
    $mean = ($ms | Measure-Object -Average).Average
    $intervalMean = ($valid.sample_interval_ms | Measure-Object -Average).Average
    Write-Output ('{0} 30/30 mean={1:F3}, median={2:F3}, P95={3:F3}, max={4:F3}, sample={5:F3}, other={6:F3} ms' -f
        $name,$mean,(($ms[14]+$ms[15])/2),$ms[28],$ms[-1],$intervalMean,($mean-$intervalMean))
}
try {
    Measure-ProcessRequest app list
    Measure-ProcessRequest app status
    foreach ($metric in 'memory','cpu','gpu','all') {
        Measure-ProcessRequest pid $metric
        Measure-ProcessRequest pair $metric
    }
} finally {
    if ($measurements.Count) { $measurements | Export-Csv -LiteralPath $csv -NoClobber }
    Write-Output $csv
}
