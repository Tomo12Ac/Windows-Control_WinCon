# Only the isolated Stage 7 fixture is touched. FileShare.Read excludes concurrent
# writers, but Windows allows a change to the last-write timestamp during a read.
if (!$server -or $stage -ne "$runRoot\Bin-V2" -or $base -ne "$stage\Work\Stage7Fixture" -or
    $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe" -or $Suite -notin 'All','HashChange') {
    throw 'Use Test-Files.ps1 -Suite HashChange.'
}
$path = "$base\hash-change.bin"
$file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
try { $file.SetLength(16MB) } finally { $file.Dispose() }
$request = @{op='hash';path=$path}
$expected = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
function Assert-StableHash {
    $actual = (Invoke-FileCheck $request).data
    if ($actual.hash -cne $expected -or $actual.bytes -ne 16MB) { throw 'Stable content did not match.' }
}
Assert-StableHash
$tick = [datetime]::UtcNow.AddDays(-1)
foreach ($jobMode in $false,$true) {
    $body = $request + @{job=$jobMode}
    $content = [Net.Http.StringContent]::new(($body | ConvertTo-Json -Compress),[Text.Encoding]::UTF8,'application/json')
    try {
        $task = $http.PostAsync("$origin/file",$content)
        $updates = 0
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $jobId = $null
        do {
            $tick = $tick.AddSeconds(2)
            [IO.File]::SetLastWriteTimeUtc($path,$tick)
            $updates++
            [Threading.Thread]::Sleep(1)
            if ($jobMode -and $task.IsCompleted) {
                $route = if ($jobId) { "/job/$jobId" } else { '/file' }
                $reply = (Read-FileReply ($task.GetAwaiter().GetResult()) 200 $route).data
                if (!$jobId) {
                    if (!$reply.accepted -or !$reply.job_id) { throw 'Missing hash job receipt.' }
                    $jobId = $reply.job_id
                } elseif ($reply.job_id -ne $jobId) { throw 'Wrong hash job.' }
                elseif ($reply.state -eq 'done') { break }
                $task = $http.GetAsync("$origin/job/$jobId")
            }
            if ($clock.Elapsed.TotalSeconds -gt 4) { throw 'Hash change was not observed within the test budget.' }
        } while ($jobMode -or !$task.IsCompleted)
        if (!$jobMode) {
            $reply = Read-FileReply ($task.GetAwaiter().GetResult()) 409 'hash while modified'
        } elseif ($reply.outcome -ne 'failed' -or $null -ne $reply.result) {
            throw "Expected a failed hash job with no result, got $($reply.outcome)."
        }
        if ($reply.error.code -cne 'busy' -or !$reply.error.retryable -or $reply.data.hash -or $reply.hash -or
            $updates -lt 2 -or [IO.File]::GetLastWriteTimeUtc($path) -ne $tick) {
            throw 'Changed file returned a digest, lacked a retryable busy error, or timestamp change was not verified.'
        }
        Assert-StableHash
        Write-Output "PASS hash job=$jobMode, $updates timestamp changes, busy without digest, stable retry matched"
    } finally { $content.Dispose() }
}
