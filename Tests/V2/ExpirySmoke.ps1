# Lifetime and desktop contention, only through the simulated host.
if (!$ExpirySmoke -or $mode -ne '--stage9-test' -or !$http) { throw 'Use Test-Screen.ps1 -ExpirySmoke' }
$start = Invoke-FixtureReply ($plain + @{
    op='move';x=0;y=0;post_capture=@{monitor=0;x=80;y=60;width=320;height=180;output_width=160}
})
$elapsed = [Diagnostics.Stopwatch]::StartNew()
$id = $start.data.post_capture.data.capture_id
if (!$id) { throw 'Missing retained capture' }
$heldFrame = Get-TestFrame "&capture_id=$id"
$oldMove = $heldFrame + @{op='move';x=10;y=12}
Assert-InputAt $oldMove 101 85

# Two clicks with a long gap leave time to observe the shared lock and interrupt the second step.
$sequence = $plain + @{
    op='sequence';steps=@(@{op='move';x=5;y=6},@{op='click';x=30;y=40;count=2;interval_ms=4000},
        @{op='move';x=50;y=60})
}
$payload = [Net.Http.StringContent]::new(($sequence | ConvertTo-Json -Depth 6 -Compress), [Text.Encoding]::UTF8, 'application/json')
try {
    $pending = $http.PostAsync('/input',$payload)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $probe = $http.GetAsync('/screen/monitors').GetAwaiter().GetResult()
        try { $busy = [int]$probe.StatusCode -eq 409 } finally { $probe.Dispose() }
        if ($busy) { break }
        if ($pending.IsCompleted -or $watch.ElapsedMilliseconds -gt 2000) { throw 'Never acquired desktop' }
        Start-Sleep -Milliseconds 20
    } while ($true)
    Start-Sleep -Milliseconds 100
    Get-TestFrame "&capture_id=$id" 409
    $reading = Invoke-FixtureReply @{pid=101} 409 '/ui'
    $cursor = Invoke-FixtureReply @{op='cursor_position'} 409
    $other = Invoke-FixtureReply ($plain + @{op='move';x=200;y=200}) 409
    foreach ($reply in $reading,$cursor,$other) {
        if ($reply.error.code -ne 'busy') { throw 'Desktop contention was not reported' }
    }
    $release = (Invoke-FixtureReply @{op='release_all'}).data
    $response = $pending.GetAwaiter().GetResult()
    try {
        $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if (!$release.interrupted -or $release.remaining_count -ne 0 -or [int]$response.StatusCode -ne 409 -or
            $body.error.code -ne 'busy' -or $body.error.retryable -ne $false -or $body.data.reason -ne 'release_all' -or
            $body.data.executed_count -ne 1 -or $body.data.failed_index -ne 1 -or $body.data.partial -ne $true) {
            throw "Unexpected interruption: $($body | ConvertTo-Json -Compress)"
        }
    } finally { $response.Dispose() }
} finally { $payload.Dispose() }
Assert-Position 30 40
$ui = (Invoke-FixtureReply @{pid=101;filter=@{role='Button'}} 200 '/ui').data
if ($ui.matched_count -lt 1) { throw 'UI failed after interruption' }
Write-Output 'PASS shared lock, release_all, executed=1 index=1 partial=true, no third move, UI available again'

# Only actual elapsed time counts. Looking up a retained frame must not renew its ID.
function Wait-CaptureAge([int]$ms) {
    $left = $ms - $elapsed.ElapsedMilliseconds
    if ($left -gt 0) { Start-Sleep -Milliseconds $left }
}
Wait-CaptureAge 56000
$recent = Get-TestFrame '&x=100&y=140&width=40&height=20'
$again = Get-TestFrame "&capture_id=$id"
if ($again.capture_id -ne $id) { throw 'Capture identity changed' }
Assert-InputAt $oldMove 101 85
Write-Output "PASS retained image and coordinates still valid at $($elapsed.ElapsedMilliseconds) ms"
Wait-CaptureAge 61000
Assert-InputAt ($recent + @{op='move';x=10;y=15}) 110 155
Get-TestFrame "&capture_id=$id" 400
Assert-InputAt $oldMove 110 155 400
Write-Output "PASS expired bytes and coordinates rejected at $($elapsed.ElapsedMilliseconds) ms, recent ID valid"
