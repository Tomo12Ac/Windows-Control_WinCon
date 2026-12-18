# Dot-sourced from Test-Files.ps1. All paths are unique to this run of ScreenHarness.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite Jobs'
}
function Get-InterruptedUploadState {
    $reply = $http.GetAsync("$origin/requests?client_request_id=interrupted-upload").GetAwaiter().GetResult()
    try {
        $record = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ([int]$reply.StatusCode -eq 404 -and $record.error.code -eq 'not_found') { return 'not_found' }
        if (!$record.ok -or $record.data.endpoint -ne '/file/upload') { throw 'Invalid upload request record.' }
        return $record.data.state
    } finally { $reply.Dispose() }
}
$jobsDir = [IO.Directory]::CreateDirectory("$base\jobs").FullName
$original = "$jobsDir\original.bin"
$gold = [byte[]](123,89,0,1)
[IO.File]::WriteAllBytes($original,$gold)
$hashJob = @{op='hash'; path=$original; job=$true; client_request_id='hash-job'}
$hashId = Start-FileJob $hashJob
$done = Wait-FileJob $hashId
if ($done.result.hash -cne (Get-FileDigest $gold) -or $done.progress_percent -ne 100 -or
    (Invoke-FileCheck $hashJob).data.state -ne 'done') { throw 'Job hash or replay mismatch.' }
$listing = (Get-FileReply '/job?state=done&client_request_id=hash-job').data.jobs
if ($listing.Count -ne 1 -or $listing[0].job_id -ne $hashId -or
    'result' -in $listing[0].PSObject.Properties.Name) { throw 'Job list included the payload or duplicated the job.' }
$null = Invoke-FileCheck @{op='search';path=$jobsDir;pattern='*';job=$true;client_request_id='hash-job'} 400
$null = Invoke-FileCheck @{} 404 "/job/$([guid]::NewGuid())/cancel"
$null = Invoke-FileCheck @{other=$true} 400 "/job/$hashId/cancel"
Write-Output 'PASS job UUID, hash, summary/detail, filtering, replay, previous ID conflict, invalid cancel'

# Small, deliberately line-dense input provides an observable running period without long load.
$manyLines = "$jobsDir\many.txt"
[IO.File]::WriteAllText($manyLines, (("x" + [char]10) * 4MB))
$work = @{op='search_text';path=$jobsDir;pattern='many.txt';query='absent'}
$timeout = Invoke-FileCheck ($work + @{timeout_ms=1}) 504
if ($timeout.error.code -ne 'timeout' -or !$timeout.error.retryable -or $timeout.data.matches) { throw 'Search deadline misreported.' }
$timeoutId = Start-FileJob ($work + @{job=$true;timeout_ms=1})
$expired = Wait-FileJob $timeoutId 'timed_out'
if ($expired.error.code -ne 'timeout' -or !$expired.error.retryable -or $null -ne $expired.result) { throw 'Timed-out job returned results.' }
$one = Start-FileJob ($work + @{job=$true;client_request_id='running-one'})
$two = Start-FileJob ($work + @{job=$true;client_request_id='running-two'})
$blocked = Invoke-FileCheck @{op='hash';path=$original;job=$true} 409
if ($blocked.error.code -ne 'busy' -or !$blocked.error.retryable) { throw 'Excess job was not refused.' }
if ((Get-FileReply '/job?state=running').data.jobs.Count -ne 2) { throw 'Could not observe both running jobs.' }
foreach ($active in $one,$two) {
    $request = @{client_request_id="cancel-$active"}
    $api = "/job/$active/cancel"
    $stopped = (Invoke-FileCheck $request 200 $api).data
    if (!$stopped.accepted -or $stopped.job_id -ne $active -or
        (Invoke-FileCheck $request 200 $api).data.state -ne 'done') { throw 'Cancel acknowledgement or replay failed.' }
}
foreach ($active in $one,$two) {
    $stopped = Wait-FileJob $active 'cancelled'
    $after = (Invoke-FileCheck @{} 200 "/job/$active/cancel").data
    if (!$stopped.cancel_requested -or $null -ne $stopped.result -or $after.accepted -ne $false -or
        $after.outcome -ne 'cancelled') { throw 'Unexpected terminal state after cancellation.' }
}
$reuse = Start-FileJob @{op='directory_size';path=$jobsDir;job=$true}
if ((Wait-FileJob $reuse).result.bytes -ne (8MB + $gold.Length)) { throw 'Job slot did not recover.' }
Write-Output 'PASS sync/async deadline, two concurrent jobs, excess busy, cancellation, replay, terminal state, slots reused'

# Same interruption pattern as Foundation/FileEndpointChecks, only on the self-bound test fixture.
$connections = [Collections.Generic.List[Net.Sockets.TcpClient]]::new()
$limit = $settings.file_transfer_concurrency
if ($limit -ne 4) { throw 'Expected the default four transfer slots for this fixture.' }
$endpoint = [uri]$origin
try {
    for ($i = 0; $i -lt $limit; $i++) {
        $socket = [Net.Sockets.TcpClient]::new()
        $connections.Add($socket)
        $socket.Connect([ipaddress]::Parse($endpoint.Host),18767)
        $path = if ($i -lt 1) { $original } else { "$jobsDir\part-$i.bin" }
        $route = '/file/upload?path=' + [Uri]::EscapeDataString($path)
        if ($i -eq 0) { $route += '&client_request_id=interrupted-upload' }
        $crlf = [Environment]::NewLine
        $headers = ("POST $route HTTP/1.1","Host: $($endpoint.Authority)",'Content-Type: application/octet-stream',
            'Content-Length: 10','','x') -join $crlf
        $wire = [Text.Encoding]::ASCII.GetBytes($headers)
        $socket.GetStream().Write($wire,0,$wire.Length)
    }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (@([IO.Directory]::GetFiles($jobsDir,'.wincon-*.tmp')).Count -ne ($limit-1) -or
        @([IO.Directory]::GetFiles("$stage\Work\Temp")).Count -eq 0) {
        if ($watch.Elapsed.TotalSeconds -gt 5) { throw 'Interrupted transfer did not reach the staging files.' }
        Start-Sleep -Milliseconds 20
    }
    $during = Get-InterruptedUploadState
    $sameMetadata = [byte[]]::new(10)
    $repeat = (Send-FileBytes $original $sameMetadata 'interrupted-upload').data
    if ($repeat.state -ne 'running') { throw 'A partial upload retry was not found with all slots occupied.' }
    $null = Send-FileBytes $original $gold 'interrupted-upload' 400
    $extra = Get-FileReply "/file/download?path=$([Uri]::EscapeDataString($original))" 409
    if ($extra.error.code -ne 'busy') { throw 'Transfer slots did not limit new work.' }
} finally {
    foreach ($socket in $connections) { $socket.Dispose() }
}
$watch = [Diagnostics.Stopwatch]::StartNew()
while (@([IO.Directory]::GetFiles($jobsDir,'.wincon-*.tmp')).Count -or
    @([IO.Directory]::GetFiles("$stage\Work\Temp")).Count) {
    if ($watch.Elapsed.TotalSeconds -gt 5) { throw 'Transfer scratch file not removed.' }
    Start-Sleep -Milliseconds 20
}
do {
    $after = Get-InterruptedUploadState
    if ($after -eq 'failed') { break }
    Start-Sleep -Milliseconds 20
} while ($watch.Elapsed.TotalSeconds -lt 5)
if ($during -ne 'running' -or $after -ne 'failed') { throw "Upload interrupted: $during to $after" }
$failed = (Send-FileBytes $original $sameMetadata 'interrupted-upload').data
if ($failed.state -ne 'failed' -or !$failed.error_code) { throw 'Failed receipt lost on retry.' }
$null = Send-FileBytes "$jobsDir\part-retry.bin" $sameMetadata 'interrupted-upload' 400
$null = Send-FileBytes $original $gold 'interrupted-upload' 400
Assert-FileContent $original $gold
if ([IO.Directory]::GetFiles($jobsDir,'part-*.bin').Length) { throw 'Partial transfer published.' }
$retrieved = $http.GetByteArrayAsync("$origin/file/download?path=$([Uri]::EscapeDataString($original))").GetAwaiter().GetResult()
if ((Get-FileDigest $retrieved) -cne (Get-FileDigest $gold)) { throw 'Transfer did not recover.' }
Write-Output "PASS four interrupted uploads, extra busy, original retained, no leftovers, recovered. Record during=$during after=$after"

$oldJob = Start-FileJob ($work + @{job=$true;client_request_id='shutdown-case'})
if ((Get-FileReply "/job/$oldJob").data.state -ne 'running') { throw 'Job finished before shutdown.' }
Stop-FileHost
Start-FileHost
$null = Get-FileReply "/job/$oldJob" 404
$null = Get-FileReply '/requests?client_request_id=shutdown-case' 404
if ((Get-FileReply '/job').data.jobs.Count -ne 0) { throw 'Old jobs survived restart.' }
Assert-FileContent $original $gold
Write-Output 'PASS orderly shutdown with job running, old job/receipt no longer available after restart'
