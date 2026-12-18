# Dot-sourced only by Test-Screen.ps1 -FileSmoke. Small response checks, no real input or source deletion.
if (!$FileSmoke -or !$http -or !$stage) { throw 'Use Test-Screen.ps1 -FileSmoke' }
function Invoke-FileJobSmoke([hashtable]$request) {
    $accept = Invoke-FixtureReply $request
    $id = $accept.data.job_id
    if (!$accept.data.accepted -or !$id) { throw 'No job receipt' }
    for ($i = 0; $i -lt 100; $i++) {
        $response = $http.GetStringAsync("/job/$id").GetAwaiter().GetResult() | ConvertFrom-Json -Depth 12
        if ($response.data.state -eq 'done') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($response.data.outcome -ne 'succeeded' -or $response.data.result.cleanup_incomplete) {
        throw "Unexpected job response $($request.op) $($response.data.outcome) $($response.data.error.code) $($response.data.error.message)"
    }
    Write-Output "PASS $($request.op) job receipt and result"
    if ($request.delete_source) {
        if ($response.data.result.source_deleted -ne $true) {
            throw "Fixture retained: $($response.data.result.delete_reason)"
        }
        $records = @(Get-ChildItem -LiteralPath "$stage\Logs" -Filter 'wincon-*.jsonl' |
            Select-String -SimpleMatch $id | ForEach-Object { $_.Line | ConvertFrom-Json } |
            Where-Object job_id -eq $id)
        foreach ($index in 0,1) {
            $ranges = @($records | Where-Object file_index -eq $index)
            if ($ranges.Count -ne 4 -or @($ranges | Where-Object { $_.length -ne 30 -or $_.result -ne 'matched' }).Count) {
                throw "Missing verification ranges for test file $index"
            }
        }
        Write-Output 'PASS disposable sources only, two files with four 30-byte comparisons each'
    }
    $cancel = Invoke-FixtureReply @{} 200 "/job/$id/cancel"
    if ($cancel.data.accepted -ne $false) { throw 'Completed job returned accepted=true' }
}
$base = [IO.Directory]::CreateDirectory("$stage\Work\Stage7Fixture")
if ($base.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked test folder' }
$folder = Join-Path $base.FullName ([guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $folder) { throw 'Fixture exists' }
[void][IO.Directory]::CreateDirectory($folder)
try {
    $path = Join-Path $folder 'サンプル.txt'
    [IO.File]::WriteAllText($path, 'Stage7 こんにちは')
    $batch = Invoke-FixtureReply @{ op = 'batch'; items = @(
        @{ op = 'search'; path = $folder; pattern = '*.txt' }
        @{ op = 'search_text'; path = $folder; query = 'こんにちは' }
        @{ op = 'directory_size'; path = $folder }
        @{ op = 'read_range'; path = $path; offset = 0; length = 4 }
        @{ op = 'attributes'; path = $path }
        @{ op = 'info'; path = $path }
        @{ op = 'read'; path = $path }
        @{ op = 'list'; path = $folder }
    )}
    if ($batch.data.succeeded_count -ne 8 -or $batch.data.results[1].data.count -ne 1) { throw 'Unexpected batch result' }
    Write-Output 'PASS batch, search, search_text, directory_size, read_range, attributes, info, read and list'
    Invoke-FileJobSmoke @{ op = 'hash'; path = $path; job = $true; client_request_id = 'stage7-hash' }
    $jobs = $http.GetStringAsync('/job?client_request_id=stage7-hash').GetAwaiter().GetResult() | ConvertFrom-Json
    if ($jobs.data.jobs.Count -ne 1) { throw 'Unexpected job list' }
    foreach ($format in '7z','zip','tar','wim') {
        $archive = Join-Path $folder "fixture.$format"
        $restored = Join-Path $folder "restored-$format"
        Invoke-FileJobSmoke @{ op = 'compress'; path = $path; destination = $archive; format = $format }
        Invoke-FileJobSmoke @{ op = 'extract'; path = $archive; destination = $restored }
        if ([IO.File]::ReadAllText("$restored\サンプル.txt") -ne 'Stage7 こんにちは' -or ![IO.File]::Exists($path)) {
            throw 'Unexpected fixture result'
        }
        Write-Output "PASS tiny $format round trip, source retained"
    }
    Write-Output 'PASS completed-job cancel and job list'
    # Only the two disposable inputs created below may be removed by this job.
    $samples = [IO.Directory]::CreateDirectory("$folder\sample").FullName
    [IO.File]::WriteAllText("$samples\text.txt", ('日本語' * 40))
    [IO.File]::WriteAllBytes("$samples\data.bin", [byte[]](0..255))
    Invoke-FileJobSmoke @{ op = 'compress'; path = $samples; destination = "$folder\sample.7z";
        format = '7z'; delete_source = $true }
} finally {
    $actual = (Resolve-Path -LiteralPath $folder).ProviderPath
    if ($actual -eq $folder -and [IO.Path]::GetDirectoryName($actual) -eq $base.FullName -and
        !((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
