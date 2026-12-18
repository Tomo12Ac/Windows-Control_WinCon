# The operator controls the real session. All image and pointer data are synthetic.
if (!$SessionLock -or !$http -or $mode -ne '--stage9-test') { throw 'Use Test-Screen.ps1 -SessionLock' }
function Get-TestSession {
    $reply = $http.GetStringAsync('/health').GetAwaiter().GetResult() | ConvertFrom-Json
    if (!$reply.ok -or $server.HasExited) { throw 'Test host unavailable' }
    $reply.data.session_state
}
function Wait-TestSession([string]$state) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $hits = 0
    do {
        if ((Get-TestSession) -eq $state) {
            $hits++
            if ($hits -ge 3) { return }
        } else { $hits = 0 }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt 180)
    throw "Session did not reach $state"
}
function Assert-LockedGet([string]$path) {
    $reply = $http.GetAsync($path).GetAwaiter().GetResult()
    try {
        if ([int]$reply.StatusCode -ne 423) { throw "Expected locked, got $($reply.StatusCode)" }
        $errorBody = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($errorBody.ok -or $errorBody.error.code -ne 'locked') { throw 'Unexpected locked reply' }
    } finally { $reply.Dispose() }
}
if ($health.data.session_state -ne 'ready' -or 'ui' -notin $health.data.capabilities) { throw 'Expected ready state' }
$move = @{op='move';monitor=0;width=640;height=360;x=15;y=20;layout_fingerprint=$layout.data.layout_fingerprint}
$initial = Invoke-FixtureReply ($move + @{post_capture=@{monitor=0;output_width=160}})
$id = $initial.data.post_capture.data.capture_id
if (!$initial.data.sent -or !$id) { throw 'Missing synthetic frame' }
Test-ImageReply "&capture_id=$id" 'image/png' 160 90
$null = Invoke-FixtureReply @{pid=101} 200 '/ui'
Write-Output 'READY for manual lock; simulated image and pointer only'
Wait-TestSession 'locked'
Assert-LockedGet '/screen/monitors'
Assert-LockedGet '/screen?monitor=0'
Assert-LockedGet "/screen?monitor=0&capture_id=$id"
$move.x = 80
foreach ($r in @((Invoke-FixtureReply @{pid=101} 423 '/ui'),(Invoke-FixtureReply @{op='cursor_position'} 423),
    (Invoke-FixtureReply $move 423))) {
    if ($r.error.code -ne 'locked') { throw 'Expected locked reply' }
}
$release = (Invoke-FixtureReply @{op='release_all'}).data
if ($release.remaining_count -ne 0 -or $release.released_count -ne 0 -or (Get-TestSession) -ne 'locked') {
    throw 'Unexpected release or session changed'
}
Write-Output 'PASS locked; 423 for layout, new image, retained image, UI, position and movement; idle release available'
Wait-TestSession 'ready'
$cursor = (Invoke-FixtureReply @{op='cursor_position'}).data
if ($cursor.x -ne 15 -or $cursor.y -ne 20) { throw 'Rejected input changed the cursor' }
$null = Invoke-FixtureReply $move
$cursor = (Invoke-FixtureReply @{op='cursor_position'}).data
if ($cursor.x -ne 80 -or $cursor.y -ne 20) { throw 'Input did not recover' }
Test-ImageReply '' 'image/png' 640 360
$ui = (Invoke-FixtureReply @{pid=101} 200 '/ui').data
if ($ui.count -ne 6 -or (Get-TestSession) -ne 'ready') { throw 'UI did not recover' }
Write-Output 'PASS unlocked; no deferred movement, input, capture and UI available without restart'
