# Run only in the disposable copy created by Test-Files.ps1 -Suite Timing.
if ($Suite -notin 'Timing','TransferTiming' -or !$server -or $base -ne "$stage\Work\Stage7Fixture" -or
    $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe" -or ([uri]$origin).Port -ne 18767) {
    throw 'Use Test-Files.ps1 -Suite Timing.'
}
$dir = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
$kind = $Suite -eq 'TransferTiming' ? 'transfer-v2' : 'files-v2'
$csv = Join-Path $dir "$kind-$runName.csv"
$rows = [Collections.Generic.List[object]]::new()
$payload = [byte[]]::new(1MB)
[Random]::new(20261216).NextBytes($payload)
$digest = Get-FileDigest $payload

function Measure-FileRound([string]$Name, [int]$Trial) {
    $folder = "$base\input-$($Trial.ToString('D2'))"
    $path = "$folder\fixture.bin"
    if ($Name -in 'upload-id','upload-replay') { $path = "$folder\with-id.bin" }
    $archive = "$folder.7z"
    $restore = "$base\restore-$($Trial.ToString('D2'))"
    $req = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,"$origin/file")
    $isJob = $Name -in 'compress','extract'
    $watch = [Diagnostics.Stopwatch]::new()
    $cpuBefore = $deadline = $null
    $receiptMs = $jobMs = $null
    $issue = ''
    $response = $null
    $counter = 0
    $sent = $received = 0L
    try {
        if ($isJob) {
            $body = if ($Name -eq 'compress') {
                @{op='compress';path=$folder;destination=$archive;format='7z';archive_test=$true
                    level=3;method='lzma2';threads=1;dictionary_bytes=1MB;solid_block_bytes=0;memory_limit_bytes=128MB}
            } else {
                @{op='extract';path=$archive;destination=$restore}
            }
            $req.Content = [Net.Http.StringContent]::new(($body | ConvertTo-Json -Compress),[Text.Encoding]::UTF8,'application/json')
        } else {
            $route = $Name -eq 'download' ? 'download' : 'upload'
            $url = "$origin/file/$($route)?path=$([uri]::EscapeDataString($path))"
            if ($Name -in 'upload-id','upload-replay') { $url += "&client_request_id=trial-$Trial" }
            $req.RequestUri = $url
            if ($route -eq 'upload') {
                [void][IO.Directory]::CreateDirectory($folder)
                $req.Content = [Net.Http.ByteArrayContent]::new($payload)
                $req.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/octet-stream')
            } else { $req.Method = [Net.Http.HttpMethod]::Get }
        }
        $sent = [long]$req.Content.Headers.ContentLength
        $server.Refresh()
        $cpuBefore = $server.TotalProcessorTime
        $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
        $counter++
        $watch.Start()
        $response = $http.SendAsync($req,$deadline.Token).GetAwaiter().GetResult()
        $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        $firstMs = $watch.Elapsed.TotalMilliseconds
        if (!$isJob) { $watch.Stop() }
        while ($true) {
            $received += $bytes.Length
            if (!$response.IsSuccessStatusCode) {
                $issue = switch ([int]$response.StatusCode) { 409 {'busy'} 504 {'timeout'} default {"http_$([int]$response.StatusCode)"} }
                throw "Unexpected $Name response: $issue"
            }
            if ($Name -eq 'download') { break }
            $reply = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -DateKind String
            if (!$reply.ok) { throw "Failed $Name" }
            $data = $reply.data
            if (!$isJob) { break }
            if ($counter -eq 1) {
                if (!$data.accepted -or !$data.job_id) { throw 'Archive job was not accepted.' }
                $id = [guid]::ParseExact($data.job_id,'D')
                $receiptMs = $firstMs
            } else {
                if ($data.job_id -ne $id.ToString() -or $data.op -ne $Name -or $data.kind -ne 'file') { throw 'Job mismatch.' }
                if ($data.state -eq 'done') {
                    $watch.Stop()
                    if ($data.outcome -ne 'succeeded' -or $data.result.files_processed -ne 1 -or
                        $data.result.bytes_processed -ne $payload.Length -or $data.result.partial -or $data.result.cleanup_incomplete) {
                        throw "Invalid $Name result: $($data.error.code)"
                    }
                    $jobMs = ([datetimeoffset]::Parse($data.finished_at) - [datetimeoffset]::Parse($data.started_at)).TotalMilliseconds
                    if ($jobMs -lt 0) { throw 'Invalid job timestamps.' }
                    break
                }
                if ($data.state -ne 'running') { throw 'Invalid job state.' }
            }
            $response.Dispose()
            if ($watch.Elapsed.TotalSeconds -ge 30) { $issue='timeout'; throw 'Archive job timed out.' }
            Start-Sleep -Milliseconds 40
            $deadline.Token.ThrowIfCancellationRequested()
            $counter++
            $response = $http.GetAsync("$origin/job/$id",$deadline.Token).GetAwaiter().GetResult()
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            if ($watch.Elapsed.TotalSeconds -gt 30) { $issue='timeout'; throw 'Archive job timed out.' }
        }
        switch ($Name) {
            { $_ -in 'upload','upload-id' } {
                if ($data.bytes_written -ne $payload.Length) { throw 'Wrong upload size.' }
                Assert-FileContent $path $payload
            }
            'upload-replay' {
                if ($data.state -ne 'done' -or $data.endpoint -ne '/file/upload' -or $data.client_request_id -ne "trial-$Trial") {
                    throw 'Unexpected upload replay receipt.'
                }
                Assert-FileContent $path $payload
            }
            download {
                if ($bytes.Length -ne $payload.Length -or (Get-FileDigest $bytes) -cne $digest) { throw 'Download mismatch.' }
            }
            compress {
                Assert-FileContent $path $payload
                if ((Get-Item -LiteralPath $archive).Length -lt 1) { throw 'Empty archive.' }
            }
            extract {
                Assert-FileContent "$restore\$([IO.Path]::GetFileName($folder))\fixture.bin" $payload
                Assert-FileContent $path $payload
            }
        }
    } catch [OperationCanceledException] {
        $issue = 'timeout'
        throw
    } catch [Net.Http.HttpRequestException] {
        $issue = 'transport'
        throw
    } catch {
        if (!$issue) { $issue = 'unexpected_result' }
        throw
    } finally {
        $watch.Stop()
        if ($deadline) { $deadline.Dispose() }
        if ($response) { $response.Dispose() }
        $req.Dispose()
        $server.Refresh()
        $rows.Add([pscustomobject]@{
            name=$Name; sample=$Trial; error=$issue; requests=$counter; ms=$watch.Elapsed.TotalMilliseconds
            accepted_ms=$receiptMs; job_ms=$jobMs; source_bytes=$payload.Length; request_bytes=$sent; response_bytes=$received
            host_cpu_delta_ms=if ($null -ne $cpuBefore) { ($server.TotalProcessorTime-$cpuBefore).TotalMilliseconds }
            private_bytes=$server.PrivateMemorySize64
            working_set_bytes=$server.WorkingSet64; handles=$server.HandleCount; threads=$server.Threads.Count
        })
    }
}
try {
    $names = if ($Suite -eq 'TransferTiming') { 'upload','upload-id','upload-replay' }
        else { 'upload','download','compress','extract' }
    foreach ($name in $names) {
        for ($trial=0; $trial -le 30; $trial++) { Measure-FileRound $name $trial }
        $cases = @($rows | Where-Object { $_.name -eq $name -and $_.sample -gt 0 -and !$_.error })
        if ($cases.Count -ne 30) { throw "Incomplete $name measurements." }
        $mean = ($cases.ms | Measure-Object -Average).Average
        Write-Output ('PASS {0} n=30 client={1:F3} ms {2:F2} MiB/s, original SHA-256={3}' -f $name,$mean,(1000/$mean),$digest)
        if ($name -in 'compress','extract') {
            $jobMean = ($cases.job_ms | Measure-Object -Average).Average
            $accepted = ($cases.accepted_ms | Measure-Object -Average).Average
            Write-Output ('  accepted={0:F3} ms job={1:F3} ms {2:F2} MiB/s. Resource counters exclude 7z.exe.' -f
                $accepted,$jobMean,(1000/$jobMean))
        }
    }
} finally {
    if ($rows.Count) { $rows | Export-Csv -LiteralPath $csv -NoClobber }
    Write-Output $csv
}
