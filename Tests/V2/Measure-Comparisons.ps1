# Dot-sourced by Test-Screen.ps1 -MeasureComparisons. Only the synthetic desktop and input device are used.
if (!$MeasureComparisons -or $mode -ne '--stage9-test' -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe" -or
    $stage -ne "$root\Work-V2\ScreenHarness\Bin-V2" -or $layout.data.monitors[0].width -ne 640 -or
    $layout.data.monitors[0].height -ne 360 -or 'ui' -notin $health.data.capabilities) {
    throw 'Use the synthetic Test-Screen.ps1 -MeasureComparisons host.'
}
$dir = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
$unique = [guid]::NewGuid().ToString('N')
$parent = [IO.Directory]::CreateDirectory("$stage\Work\Stage7Fixture")
if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked fixture root.' }
$folder = Join-Path $parent.FullName $unique
$owned = [Collections.Generic.List[string]]::new()
$modified = [Collections.Generic.List[datetime]]::new()
$measurements = [Collections.Generic.List[object]]::new()
$loads = [Collections.Generic.List[object]]::new()
$csv = Join-Path $dir "comparisons-$unique.csv"
$loadCsv = Join-Path $dir "comparisons-load-$unique.csv"
$fp = $layout.data.layout_fingerprint
$shape = @{monitor=0;width=640;height=360;layout_fingerprint=$fp}

function Save-FixtureLoad([string]$Name,[string]$Point) {
    $server.Refresh()
    $loads.Add([pscustomobject]@{
        name=$Name; point=$Point; pid=$server.Id; utc=[datetime]::UtcNow.ToString('o')
        cpu_ms=$server.TotalProcessorTime.TotalMilliseconds; private_bytes=$server.PrivateMemorySize64
        working_set_bytes=$server.WorkingSet64; handles=$server.HandleCount; threads=$server.Threads.Count
    })
}

function Test-ComparisonReply($Plan,[byte[]]$Bytes,$Reply) {
    if ($Plan.image) {
        if ($Reply.Content.Headers.ContentType.MediaType -ne $Plan.mime -or
            $Reply.Headers.GetValues('X-MuseControl-Layout-Fingerprint') -notcontains $fp -or
            $Reply.Content.Headers.ContentLength -ne $Bytes.Length) { throw 'Image headers differ.' }
        $stream = [IO.MemoryStream]::new($Bytes)
        try {
            $image = [Drawing.Bitmap]::new($stream)
            try {
                $format = if ($Plan.mime -eq 'image/jpeg') { [Drawing.Imaging.ImageFormat]::Jpeg } else { [Drawing.Imaging.ImageFormat]::Png }
                if ($image.Width -ne $Plan.width -or $image.Height -ne $Plan.height -or $image.RawFormat.Guid -ne $format.Guid) {
                    throw 'Image size or format differs.'
                }
                # Compare points away from edges against the marker in ScreenFixture.CopyPixels.
                $scale = if ($Plan.crop) { 1 } else { 640 / $image.Width }
                foreach ($y in 10,45,80,104,170) {
                    foreach ($x in 10,55,105,145,180,215,270,310) {
                        $px = $image.GetPixel($x,$y)
                        $sx = $x * $scale + $(if ($Plan.crop) { 80 } else { 0 })
                        $sy = $y * $scale + $(if ($Plan.crop) { 60 } else { 0 })
                        if ($sx -ge 80 -and $sx -lt 240 -and $sy -ge 60 -and $sy -lt 150) {
                            if ($px.R -lt 220 -or $px.G -lt 175 -or $px.B -gt 35) { throw "Missing marker at $x,$y." }
                        } elseif ($px.B -lt 100 -or $px.R -gt 35 -or $px.G -gt 35) { throw "Unexpected marker at $x,$y." }
                    }
                }
            } finally { $image.Dispose() }
        } finally { $stream.Dispose() }
        return
    }
    $body = [Text.Encoding]::UTF8.GetString($Bytes) | ConvertFrom-Json
    if (!$body.ok) { throw "Rejected $($Plan.route)" }
    $data = $body.data
    switch ($Plan.route) {
        '/file' {
            if ($data.entries.Count -ne $Plan.expected -or $data.skipped.excluded -ne 0 -or $data.skipped.links -ne 0 -or
                $data.skipped.unreadable -ne 0) { throw 'Missing or skipped entries.' }
            for ($i=0; $i -lt $Plan.expected; $i++) {
                $entry = $data.entries[$i]
                $index = $Plan.offset + $i
                if ($entry.path -cne $owned[$index] -or $entry.name -cne [IO.Path]::GetFileName($owned[$index]) -or
                    $entry.is_directory -ne $false -or $entry.size -ne 7 -or $entry.modified_at -ne $modified[$index]) {
                    throw "Wrong path, order or metadata at index $index."
                }
            }
            if ($Plan.expected -lt 100) {
                $next = $Plan.offset + $Plan.expected
                if ($data.offset -ne $Plan.offset -or $data.count -ne $Plan.expected -or $data.has_more -ne ($next -lt 100) -or
                    ($next -lt 100 -and $data.next_offset -ne $next) -or ($next -eq 100 -and $null -ne $data.next_offset)) {
                    throw 'Missing or invalid page metadata.'
                }
            }
        }
        '/ui' {
            if ($data.truncated -or $data.count -ne $Plan.expected -or $data.windows.Count -ne 1 -or
                $data.windows[0].pid -ne 101 -or $data.elements.Count -ne 1 -or
                $data.layout_fingerprint -ne $fp) { throw 'Unexpected UI tree.' }
            $tree = $data.elements[0]
            $group = $tree.children[0]
            $nodes = $group.children
            if ($tree.text -cne 'Editor' -or $group.text -cne '操作' -or
                $nodes[0].text -cne '保存' -or $nodes[1].text -cne '名前を付けて保存') { throw 'Wrong window or controls.' }
            if ($Plan.expected -eq 4) {
                if ($data.scanned_count -ne 6 -or $data.matched_count -ne 2 -or $nodes.Count -ne 2 -or
                    $tree.children.Count -ne 1 -or $tree.matched -ne $false -or $group.matched -ne $false -or
                    !$nodes[0].matched -or !$nodes[1].matched) { throw 'Wrong UI match or ancestry.' }
            } elseif ($tree.children.Count -ne 2 -or $tree.children[1].text -cne '閉じる' -or
                $nodes.Count -ne 3 -or $nodes[2].text -cne '保存先') {
                throw 'Wrong default UI tree.'
            }
        }
        '/input' {
            if (!$data.sent -or ($Plan.expected -and $data.executed_count -ne $Plan.expected)) { throw 'Incomplete simulated input.' }
        }
        default { throw 'Unknown fixture operation.' }
    }
}
function Measure-FixtureCase([string]$Name,[object[]]$Plans,[switch]$Parallel,[switch]$Reconnect) {
    for ($trial=0; $trial -le 30; $trial++) {
        if ($trial -eq 1) { Save-FixtureLoad $Name 'start' }
        if ($trial -eq 16) { Save-FixtureLoad $Name 'middle' }
        $requests = [Collections.Generic.List[Net.Http.HttpRequestMessage]]::new()
        $replies = [Collections.Generic.List[Net.Http.HttpResponseMessage]]::new()
        $bodies = [Collections.Generic.List[byte[]]]::new()
        $sent = $received = 0L
        $failure = ''
        $timer = [Diagnostics.Stopwatch]::new()
        try {
            foreach ($plan in $Plans) {
                $req = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$plan.route)
                $requests.Add($req)
                if ($plan.body) {
                    $req.Method = [Net.Http.HttpMethod]::Post
                    $req.Content = [Net.Http.StringContent]::new(($plan.body | ConvertTo-Json -Compress -Depth 8),[Text.Encoding]::UTF8,'application/json')
                    $sent += $req.Content.Headers.ContentLength
                }
                if ($Reconnect) { $req.Headers.ConnectionClose = $true }
            }
            # One timed sample covers the entire user-visible operation (including all pages or the final image).
            $timer.Start()
            if ($Parallel) {
                $pending = [Collections.Generic.List[Threading.Tasks.Task[Net.Http.HttpResponseMessage]]]::new()
                foreach ($req in $requests) { $pending.Add($http.SendAsync($req)) }
                foreach ($task in $pending) { $replies.Add($task.GetAwaiter().GetResult()) }
                foreach ($r in $replies) { $bodies.Add($r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()) }
            } else {
                foreach ($req in $requests) {
                    $r = $http.SendAsync($req).GetAwaiter().GetResult()
                    $replies.Add($r)
                    $bodies.Add($r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult())
                }
            }
            $timer.Stop()
            for ($j=0; $j -lt $Plans.Count; $j++) {
                $received += $bodies[$j].Length
                if (!$replies[$j].IsSuccessStatusCode) {
                    $status = [int]$replies[$j].StatusCode
                    $failure = switch ($status) { 409 { 'busy' } 504 { 'timeout' } default { "http_$status" } }
                    break
                }
                Test-ComparisonReply $Plans[$j] $bodies[$j] $replies[$j]
            }
        } catch [OperationCanceledException] {
            $failure = 'timeout'
        } catch [Net.Http.HttpRequestException] {
            $failure = 'transport'
        } catch {
            $failure = 'unexpected_result'
            throw
        } finally {
            $timer.Stop()
            $measurements.Add([pscustomobject]@{
                name=$Name; sample=$trial; requests=$Plans.Count; ms=$timer.Elapsed.TotalMilliseconds
                request_bytes=$sent; response_bytes=$received; error=$failure
            })
            foreach ($reply in $replies) { $reply.Dispose() }
            foreach ($req in $requests) { $req.Dispose() }
        }
    }
    Save-FixtureLoad $Name 'end'
    $cases = @($measurements | Where-Object { $_.name -eq $Name -and $_.sample -ne 0 -and !$_.error })
    $ms = @($cases.ms | Sort-Object)
    if ($ms.Count -ne 30) { throw "Incomplete measurements for $Name." }
    $mean = ($ms | Measure-Object -Average).Average
    $bytes = ($cases.response_bytes | Measure-Object -Average).Average
    Write-Output ('{0} n=30 mean={1:F3} median={2:F3} P95={3:F3} max={4:F3} ms response={5:F1} B' -f
        $Name,$mean,(($ms[14]+$ms[15])/2),$ms[28],$ms[-1],$bytes)
}
$null = New-Item -ItemType Directory -Path $folder -Force:$false
try {
    for ($i=0; $i -lt 100; $i++) {
        $item = Join-Path $folder ('item-{0:D3}.txt' -f $i)
        [IO.File]::WriteAllText($item,'fixture')
        $owned.Add($item)
        $modified.Add([IO.File]::GetLastWriteTimeUtc($item))
    }
    $list = @{op='list';path=$folder}
    $pages = @(foreach ($offset in 0,10,20,30,40,50,60,70,80,90) {
        @{route='/file';body=($list + @{offset=$offset;limit=10});expected=10;offset=$offset}
    })
    Measure-FixtureCase 'all-100' @{route='/file';body=$list;offset=0;expected=100}
    Measure-FixtureCase 'first-10' $pages[0]
    Measure-FixtureCase 'pages-10x10' $pages
    Measure-FixtureCase 'first-10-reconnect' $pages[0] -Reconnect
    Measure-FixtureCase 'read-3-serial' $pages[0..2]
    Measure-FixtureCase 'read-3-parallel' $pages[0..2] -Parallel
    Measure-FixtureCase 'ui-default' @{route='/ui';body=@{pid=101};expected=6}
    Measure-FixtureCase 'ui-matches' @{route='/ui';body=@{pid=101;filter=@{text='保存';role='button';clickable=$true}};expected=4}
    $screen = @{route='/screen?monitor=0';image=$true;mime='image/png';width=640;height=360}
    $half = @{route='/screen?monitor=0&output_width=320';image=$true;mime='image/png';width=320;height=180}
    Measure-FixtureCase 'png-original' $screen
    Measure-FixtureCase 'png-crop' @{route='/screen?monitor=0&x=80&y=60&width=320&height=180';image=$true;crop=$true;mime='image/png';width=320;height=180}
    Measure-FixtureCase 'png-half' $half
    Measure-FixtureCase 'jpeg-half' @{route='/screen?monitor=0&output_width=320&format=jpeg&quality=85';image=$true;mime='image/jpeg';width=320;height=180}
    # Use the same two simulated moves and identical final screen read. No user cursor or desktop is accessed.
    $steps = @(@{op='move';x=105;y=84},@{op='move_relative';dx=20;dy=10})
    $separate = @(@{route='/input';body=($shape + $steps[0])},@{route='/input';body=($shape + $steps[1])},$half)
    $sequence = @{route='/input';body=($shape + @{op='sequence';steps=$steps});expected=2}
    foreach ($name in 'individual-and-image','sequence-and-image') {
        if ($name -eq 'individual-and-image') { Measure-FixtureCase $name $separate }
        else { Measure-FixtureCase $name @($sequence,$half) }
        $position = (Invoke-FixtureReply @{op='cursor_position'}).data
        if ($position.x -ne 125 -or $position.y -ne 94 -or $position.layout_fingerprint -ne $fp) { throw 'Pointer endpoint differs.' }
    }
} finally {
    foreach ($path in $owned) { [IO.File]::Delete($path) }
    [IO.Directory]::Delete($folder,$false)
    if ($measurements.Count) { $measurements | Export-Csv -LiteralPath $csv -NoClobber }
    if ($loads.Count) { $loads | Export-Csv -LiteralPath $loadCsv -NoClobber }
    Write-Output $csv
}
