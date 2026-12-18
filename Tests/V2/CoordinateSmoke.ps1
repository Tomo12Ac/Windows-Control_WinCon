# Run through Test-Screen.ps1 only. The --stage9-test build simulates all pointer input.
if ((!$CoordinateSmoke -and !$ExpirySmoke) -or $mode -ne '--stage9-test' -or !$http -or !$stage) {
    throw 'Use Test-Screen.ps1 -CoordinateSmoke or -ExpirySmoke'
}
$settings = Get-Content "$stage\Config\WinCon.V2.json" -Raw | ConvertFrom-Json
if ($settings.capture_count_limit -ne 100 -or $settings.capture_retention_seconds -ne 60) {
    throw 'This boundary test expects the standard 100 captures and 60 seconds'
}
$fp = $layout.data.layout_fingerprint
function Get-TestFrame([string]$query, [int]$status = 200) {
    $response = $http.GetAsync("/screen?monitor=0$query").GetAwaiter().GetResult()
    try {
        if ([int]$response.StatusCode -ne $status) { throw "Expected $status, got $($response.StatusCode) for $query" }
        if ($status -ne 200) {
            $json = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            $code = if ($status -eq 409) { 'busy' } else { 'invalid_request' }
            if ($json.ok -or $json.error.code -ne $code) { throw "Expected $code" }
            return
        }
        $h = $response.Headers
        $id = [string]::Join('', $h.GetValues('X-MuseControl-Capture-Id'))
        if (!$id -or $h.GetValues('X-MuseControl-Layout-Fingerprint') -notcontains $fp) { throw 'Missing geometry' }
        return @{
            monitor=0; layout_fingerprint=$fp; capture_id=$id
            width=[int]([string]::Join('', $h.GetValues('X-MuseControl-Width')))
            height=[int]([string]::Join('', $h.GetValues('X-MuseControl-Height')))
        }
    } finally { $response.Dispose() }
}
function Assert-Position([int]$x, [int]$y) {
    $p = (Invoke-FixtureReply @{op='cursor_position'}).data
    if ($p.monitor -ne 0 -or $p.layout_fingerprint -ne $fp -or $p.x -ne $x -or $p.y -ne $y) {
        throw "Expected ($x,$y) on monitor 0, got ($($p.x),$($p.y))"
    }
}
function Assert-InputAt([hashtable]$request, [int]$x, [int]$y, [int]$status=200) {
    $r = Invoke-FixtureReply $request $status
    if ($status -eq 200) {
        if (!$r.data.sent -or ($request.op -eq 'sequence' -and $r.data.executed_count -ne $request.steps.Count)) {
            throw 'Input was not completed'
        }
    } elseif ($r.error.code -ne 'invalid_request' -or ($request.op -eq 'sequence' -and
        ($r.data.executed_count -ne 0 -or $r.data.partial -ne $false))) { throw 'Unexpected rejection or partial input' }
    Assert-Position $x $y
}

$plain = @{monitor=0;width=640;height=360;layout_fingerprint=$fp}
if ($ExpirySmoke) {
    . "$PSScriptRoot\ExpirySmoke.ps1"
    return
}

# The requested box is square but the JPEG returned is 160 x 90. Check pixel centres, not edges.
$a = Get-TestFrame '&x=80&y=60&width=320&height=180&output_width=160&output_height=160&format=jpeg'
if ($a.width -ne 160 -or $a.height -ne 90) { throw 'Wrong aspect fit' }
foreach ($pair in @(@(0,0,81,61),@(159,0,399,61),@(0,89,81,239),@(159,89,399,239),@(80,45,241,151))) {
    Assert-InputAt ($a + @{op='move';x=$pair[0];y=$pair[1]}) $pair[2] $pair[3]
}
Get-TestFrame "&capture_id=$($a.capture_id)" 400
$b = Get-TestFrame '&x=200&y=100&width=150&height=100&output_width=60&output_height=25&keep_aspect=false'
if ($b.width -ne 60 -or $b.height -ne 25) { throw 'Wrong independent scale' }
Assert-InputAt ($b + @{op='click';x=10;y=4}) 226 118
Assert-InputAt ($b + @{op='move_relative';dx=-1;dy=2}) 223 126
Assert-InputAt ($b + @{op='move_relative';dx=1;dy=-2}) 226 118
Assert-InputAt ($a + @{op='drag';x=0;y=0;to_x=10;to_y=10}) 101 81
Assert-InputAt ($a + @{op='sequence';steps=@(@{op='move';x=0;y=0},($b+@{op='move';x=10;y=4}))}) 226 118
Write-Output 'PASS JPEG crop, 4 corners and centre, PNG independent scales, signed half steps, drag, sequence image switch'

# Supplying invalid coordinates must not move the cursor, even if an earlier step would be valid.
foreach ($change in @(@{monitor=1},@{width=161},@{height=160},@{layout_fingerprint='expired'},
    @{capture_id='missing'},@{x=-1},@{x=160},@{y=90})) {
    $request = $a + @{op='click';x=0;y=0}
    foreach ($key in $change.Keys) { $request[$key] = $change[$key] }
    Assert-InputAt $request 226 118 400
}
foreach ($badStep in @(@{op='move';x=160;y=0},@{op='move';capture_id=$b.capture_id;x=0;y=0},
    @{op='move_relative';dx=-1000;dy=0})) {
    Assert-InputAt ($a + @{op='sequence';steps=@(@{op='move';x=0;y=0},$badStep)}) 226 118 400
}
Assert-InputAt ($a + @{op='click';x=0;y=0;post_capture=@{monitor=0;x=640;y=0;width=1;height=1}}) 226 118 400
Write-Output 'PASS 12 invalid requests, no movement or partial sequence'
Assert-InputAt ($plain + @{op='move';x=639;y=359}) 639 359
$single = Get-TestFrame '&output_width=1&output_height=1'
Assert-InputAt ($single + @{op='move';x=0;y=0}) 320 180
Write-Output 'PASS original coordinates without ID and single-pixel capture'

# Count relative movements so skipped or repeated steps are observable.
$steps = @(1..32 | ForEach-Object { @{op='move_relative'; dx=1; dy=-1} })
$batch = $plain + @{op='sequence'; steps=$steps; client_request_id='coordinate-32'}
Assert-InputAt $batch 352 148
if ((Invoke-FixtureReply $batch).data.state -ne 'done') { throw 'Sequence replay not found' }
Assert-Position 352 148
Assert-InputAt ($plain + @{op='sequence';steps=($steps + @(@{op='move';x=0;y=0}))}) 352 148 400
Assert-InputAt ($plain + @{op='sequence';steps=@()}) 352 148 400
Write-Output 'PASS 32 moves, no repeat on replay, 33 and zero steps rejected'

# A 12-second second step must time out under the 10-second default, without replay or a third step.
$slow = $plain + @{op='sequence';steps=@(@{op='move';x=10;y=20},
    @{op='click';x=45;y=55;count=2;interval_ms=12000},@{op='move';x=51;y=61})}
$limited = Invoke-FixtureReply $slow 504
if ($limited.error.code -ne 'timeout' -or $limited.error.retryable -ne $false -or
    $limited.data.executed_count -ne 1 -or $limited.data.failed_index -ne 1 -or $limited.data.partial -ne $true) {
    throw 'Unexpected sequence timeout or partial result'
}
Assert-Position 45 55
Write-Output 'PASS sequence deadline, partial second step reported and third skipped'

# Count the retained frame itself, then 99 ordinary frames. Reading retained bytes must not add an entry.
$post = (Invoke-FixtureReply ($plain + @{op='move';x=5;y=6;post_capture=@{monitor=0;x=80;y=60;width=320;height=180;output_width=160}})).data.post_capture
if (!$post.ok -or !$post.data.capture_id) { throw 'Missing retained frame' }
$id = $post.data.capture_id
$kept = Get-TestFrame "&capture_id=$id"
if ($kept.capture_id -ne $id) { throw 'Retained image received another ID' }
for ($i=1; $i -le 99; $i++) {
    $latest = Get-TestFrame '&x=0&y=0&width=1&height=1'
    if ($i -eq 1) { $next = $latest }
}
$keptMove = $kept + @{op='move';x=1;y=1}
Assert-InputAt $keptMove 83 63
$null = Get-TestFrame "&capture_id=$id"
$null = Get-TestFrame '&x=0&y=0&width=1&height=1'
Get-TestFrame "&capture_id=$id" 400
Assert-InputAt ($next + @{op='move';x=0;y=0}) 0 0
Assert-InputAt $keptMove 0 0 400
Write-Output 'PASS 100th frame retains bytes and coordinates, 101st evicts oldest only'
