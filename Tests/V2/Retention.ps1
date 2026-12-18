# Use a per-run copy with deliberately short and independent job and receipt lifetimes.
if ($Suite -ne 'Retention' -or $base -ne "$stage\Work\Stage7Fixture" -or
    $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") { throw 'Use Test-Files.ps1 -Suite Retention.' }
$sample = "$base\retention.bin"
$original = [byte[]](17,34,51)
[IO.File]::WriteAllBytes($sample, $original)
$fingerprint = Get-FileDigest $original
$keys = @('first','second','third')
$ids = @{}
foreach ($key in $keys) {
    $request = @{op='hash';path=$sample;job=$true;client_request_id=$key}
    $ids[$key] = Start-FileJob $request
    $job = Wait-FileJob $ids[$key]
    if ($job.result.hash -cne $fingerprint) { throw "Invalid result for $key." }
}
$null = Get-FileReply "/job/$($ids.first)" 404
$recent = (Get-FileReply '/job').data.jobs
if ($recent.Count -ne 2 -or $ids.second -notin $recent.job_id -or $ids.third -notin $recent.job_id) {
    throw 'Expected only the two most recent finished jobs.'
}
if ((Get-FileReply '/requests?client_request_id=first').data.state -ne 'done') {
    throw 'Removing a job also removed its receipt.'
}
Write-Output 'PASS job capacity evicts oldest completion, keeps newer jobs and original receipt'
Start-Sleep -Milliseconds 2150
$null = Get-FileReply "/job/$($ids.third)" 404
if ((Invoke-FileCheck $request).data.state -ne 'done' -or (Get-FileReply '/job').data.jobs.Count -ne 0) {
    throw 'Job expiry bypassed the longer receipt lifetime or created a new job.'
}
Start-Sleep -Milliseconds 3000
$null = Get-FileReply '/requests?client_request_id=third' 404
$next = Start-FileJob $request
if ($next -in $ids.Values -or (Wait-FileJob $next).result.hash -cne $fingerprint -or
    (Get-FileReply '/job').data.jobs.Count -ne 1) { throw 'A fresh job was not created after both expirations.' }
Assert-FileContent $sample $original
Write-Output 'PASS 2s job expiry, no repeat before 5s receipt expiry, fresh job and verified hash using same request ID'

# A 1s job deadline must take precedence over a much longer search deadline.
# Empty lines provide work without holding large strings or growing the result.
$lines = "$base\job-deadline.txt"
$block = [Text.Encoding]::ASCII.GetBytes(([string][char]10) * 64KB)
$stream = [IO.File]::Open($lines,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
try { for ($i=0; $i -lt 512; $i++) { $stream.Write($block) } }
finally { $stream.Dispose() }
$limit = Start-FileJob @{op='search_text';path=$base;pattern='job-deadline.txt';query='absent';timeout_ms=30000
    job=$true;client_request_id='deadline'}
$deadline = Wait-FileJob $limit 'timed_out'
$duration = ($deadline.finished_at - $deadline.started_at).TotalMilliseconds
if ($duration -lt 900 -or $duration -ge 30000 -or $deadline.error.code -ne 'timeout' -or
    !$deadline.error.retryable -or $deadline.cancel_requested -or $null -ne $deadline.result) {
    throw 'The job deadline did not preempt the longer operation timeout.'
}
if ((Get-FileReply '/requests?client_request_id=deadline').data.state -ne 'done' -or
    (Get-FileReply '/job?state=running').data.jobs.Count -ne 0) { throw 'Job timeout did not settle.' }
Write-Output "PASS job limit before search deadline in $duration ms, accepted receipt, no partial results"
