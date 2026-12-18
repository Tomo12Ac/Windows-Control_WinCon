# Synthetic desktop only. Pixel coordinates are local to each monitor.
if (!$MixedDpi -or $mode -ne '--stage9-test' -or !$http) { throw 'Use Test-Screen.ps1 -MixedDpi' }
$displays = $layout.data.monitors
$fp = $layout.data.layout_fingerprint
if (!$layout.ok -or !$fp -or $displays.Length -ne 3 -or ($displays.dpi -join ',') -ne '96,144,120' -or
    ($displays.x -join ',') -ne '0,-800,80' -or ($displays.y -join ',') -ne '0,-100,360') {
    throw 'Unexpected mixed-DPI fixture'
}
function Assert-FixturePosition([int]$monitor, [int]$x, [int]$y) {
    $cursor = (Invoke-FixtureReply @{op='cursor_position'}).data
    if ($cursor.monitor -ne $monitor -or $cursor.x -ne $x -or $cursor.y -ne $y -or
        $cursor.width -ne $displays[$monitor].width -or $cursor.height -ne $displays[$monitor].height -or
        $cursor.layout_fingerprint -ne $fp) {
        throw "Expected monitor $monitor ($x,$y), got $($cursor.monitor) ($($cursor.x),$($cursor.y))"
    }
}
function Test-FixtureMove([hashtable]$request, [int]$monitor, [int]$x, [int]$y, [int]$status=200) {
    $response = Invoke-FixtureReply ($request + @{layout_fingerprint=$fp}) $status
    if ($status -eq 200 -and !$response.data.sent) { throw 'Missing sent flag' }
    if ($status -eq 400 -and $response.error.code -ne 'invalid_request') { throw 'Wrong geometry error' }
    if ($status -eq 400 -and $request.op -eq 'sequence' -and
        ($response.data.executed_count -ne 0 -or $response.data.partial -ne $false)) { throw 'Sequence partially sent' }
    Assert-FixturePosition $monitor $x $y
}
$colors = @([Drawing.Color]::Gold, [Drawing.Color]::Lime, [Drawing.Color]::Red)
foreach ($n in 0,1,2) {
    $response = $http.GetAsync("/screen?monitor=$n&x=80&y=60&width=160&height=90&output_width=80").GetAwaiter().GetResult()
    try {
        $id = $response.Headers.GetValues('X-MuseControl-Capture-Id') -join ''
        if (!$response.IsSuccessStatusCode -or !$id -or $response.Headers.GetValues('X-MuseControl-Monitor') -notcontains "$n" -or
            $response.Headers.GetValues('X-MuseControl-Layout-Fingerprint') -notcontains $fp) { throw 'Capture header mismatch' }
        $stream = [IO.MemoryStream]::new($response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult())
        try {
            $bitmap = [Drawing.Bitmap]::new($stream)
            try {
                if ($bitmap.Width -ne 80 -or $bitmap.Height -ne 45 -or
                    $bitmap.GetPixel(39,22).ToArgb() -ne $colors[$n].ToArgb()) { throw "Wrong crop on monitor $n" }
            } finally { $bitmap.Dispose() }
        } finally { $stream.Dispose() }
    } finally { $response.Dispose() }
    $move = @{op='move';monitor=$n;capture_id=$id;width=80;height=45;x=39;y=22}
    Test-FixtureMove $move $n 159 105
    $move.monitor = ($n + 1) % 3
    Test-FixtureMove $move $n 159 105 400
}
Write-Output 'PASS 96/144/120 DPI crop, monitor identity, physical position and mismatched IDs'

# Left edge at x=0 and bottom edge at y=360. The lower monitor starts 80 pixels to the right.
Test-FixtureMove @{op='move';monitor=0;width=640;height=360;x=0;y=0} 0 0 0
Test-FixtureMove @{op='move_relative';dx=-1;dy=0} 1 799 100
Test-FixtureMove @{op='move_relative';dx=1;dy=0} 0 0 0
Test-FixtureMove @{op='move_relative';dx=79;dy=360} 0 0 0 400
Test-FixtureMove @{op='move_relative';dx=80;dy=360} 2 0 0
Test-FixtureMove @{op='move_relative';dx=-1;dy=0} 2 0 0 400
Test-FixtureMove @{op='move_relative';dx=0;dy=-1} 0 80 359
Test-FixtureMove @{op='sequence'; steps=@(
    @{op='move';monitor=1;width=800;height=600;x=799;y=460},
    @{op='move_relative';dx=1;dy=0}
)} 0 80 359 400
Test-FixtureMove @{op='sequence'; steps=@(
    @{op='move';monitor=1;width=800;height=600;x=799;y=460},
    @{op='move_relative';dx=81;dy=0}
)} 2 0 0
Write-Output 'PASS left and lower seams, gap rejection, invalid sequence stopped before the first move'
