#Requires -Version 7.5
# Live V2 test. Only -ClickTestButton sends a click. Reading and stall checks do not send input.
# Build Tests/DeviceProbe/WinCon.DeviceProbe.csproj --artifacts-path Work-V2/FeedbackProbe first.
[CmdletBinding()]
param([switch]$ClickTestButton, [switch]$FromImage, [ValidateRange(0, 255)][int]$Monitor = 0,
    [switch]$ReadLimits, [switch]$ReadStall)
$ErrorActionPreference = 'Stop'
if (@($ClickTestButton,$ReadLimits,$ReadStall).Where({$_.IsPresent}).Count -ne 1 -or
    (!$ClickTestButton -and ($FromImage -or $Monitor))) {
    throw 'Choose -ReadLimits, -ReadStall or -ClickTestButton.'
}
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$probe = "$root\Work-V2\FeedbackProbe\bin\WinCon.DeviceProbe\debug\WinCon.DeviceProbe.exe"
$envRoot = "$root\Work\Toolchain\dotnet-10.0.404"
if (!(Test-Path -LiteralPath $probe)) { throw 'Build FeedbackProbe first.' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class FeedbackPoint {
    [StructLayout(LayoutKind.Sequential)] public struct XY { public int X, Y; }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPhysicalPoint(XY p);
    [DllImport("user32.dll")] public static extern bool GetPhysicalCursorPos(out XY p);
    [DllImport("user32.dll")] public static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
'@
function Start-Child([string]$exe, [string[]]$arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = Split-Path -Parent $exe
    $info.CreateNoWindow = $true
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.Environment['DOTNET_ROOT'] = $envRoot
    foreach ($arg in $arguments) { $info.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($info)
}
function Read-Ready($process, [int]$timeout = 15000) {
    $line = $process.StandardOutput.ReadLineAsync()
    if (!$line.Wait($timeout) -or !$line.Result) { throw 'Child did not signal readiness' }
    $line.Result
}
function Close-Child($process) {
    if (!$process) { return }
    try {
        $process.StandardInput.Close()
        if (!$process.WaitForExit(15000) -or $process.ExitCode -ne 0) { throw 'Child shutdown failed' }
    } finally { $process.Dispose() }
}
function Get-Listener {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object Port -eq 18767
}
function Invoke-WinCon([string]$path, [hashtable]$body) {
    $options = @{ Uri="$base/$path"; NoProxy=$true; MaximumRedirection=0; OperationTimeoutSeconds=12 }
    if ($body) {
        $options.Method = 'Post'
        $options.ContentType = 'application/json'
        $options.Body = $body | ConvertTo-Json -Compress -Depth 6
    }
    $reply = Invoke-RestMethod @options
    if (!$reply.ok) { throw "Request failed: $path" }
    $reply.data
}
function Find-Button($nodes, $label) {
    foreach ($node in $nodes) {
        if ($node.role -eq 'Button' -and $node.text -ceq $label) { $node }
        Find-Button $node.children $label
    }
}
function Read-Button($data, $label) {
    $found = @(Find-Button $data.elements $label)
    if ($data.truncated -or $data.windows.Length -ne 1 -or $data.windows[0].pid -ne $target.Id -or
        $data.windows[0].handle -ne $formHandle -or $data.windows[0].title -cne $title -or
        $found.Length -ne 1 -or !$found[0].clickable -or $found[0].spans_monitors -or
        $data.layout_fingerprint -ne $layout.layout_fingerprint) { throw "Unexpected UI result for $label" }
    $found[0]
}
$server = $target = $point = $null
$title = "WinCon test $([guid]::NewGuid().ToString('N'))"
if (Get-Listener) { throw '18767 is in use' }
try {
    $server = Start-Child "$root\Bin-V2\Bin\WinCon.exe" @('--stage9')
    if ((Read-Ready $server) -cne 'READY') { throw 'V2 not ready' }
    $listeners = @(Get-Listener)
    if ($listeners.Length -ne 1 -or $server.HasExited) { throw 'Unexpected V2 listener' }
    $base = "http://$($listeners[0].Address):18767"
    $health = Invoke-WinCon 'health'
    if ($health.session_state -ne 'ready' -or 'ui' -notin $health.capabilities -or 'system' -notin $health.capabilities) { throw 'Desktop unavailable' }
    $layout = Invoke-WinCon 'screen/monitors'
    if ($ReadLimits -or $ReadStall) {
        $probeMode = if ($ReadStall) { '--stall-target' } else { '--limits-target' }
        $target = Start-Child $probe @($probeMode, $title)
        if ((Read-Ready $target) -notmatch '^(?:DEPTH|READY) (\d+)$') { throw 'Missing read-only window' }
        $formHandle = [long]$Matches[1]
        function Read-LimitResult([string]$text) {
            $data = Invoke-WinCon 'ui' @{pid=$target.Id;filter=@{text=$text}}
            if ($target.HasExited -or $data.windows.Length -ne 1 -or $data.windows[0].handle -ne $formHandle -or
                $data.windows[0].pid -ne $target.Id -or $data.windows[0].title -cne $title -or
                $data.layout_fingerprint -ne $layout.layout_fingerprint) { throw 'Wrong window or changed layout' }
            $data
        }
        if ($ReadStall) {
            $before = Read-LimitResult '読み取り試験・停止前'
            if ($before.matched_count -ne 1 -or $before.truncated) { throw 'Expected one initial label' }
            $target.StandardInput.WriteLine('stall')
            if ((Read-Ready $target) -ne 'STALL') { throw 'Probe did not stall' }
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $request = @{pid=$target.Id;filter=@{role='Text'}} | ConvertTo-Json -Compress
            $stalled = Invoke-RestMethod -Method Post -Uri "$base/ui" -ContentType 'application/json' -Body $request `
                -NoProxy -MaximumRedirection 0 -OperationTimeoutSeconds 18 -SkipHttpErrorCheck -StatusCodeVariable status
            $watch.Stop()
            Write-Output "Probe stalled: HTTP $status code=$($stalled.error.code) truncated=$($stalled.data.truncated) count=$($stalled.data.count) scanned=$($stalled.data.scanned_count) $($watch.ElapsedMilliseconds) ms"
            $healthy = Invoke-WinCon 'health'
            if ($server.HasExited -or $healthy.session_state -ne 'ready') { throw 'Host unavailable' }
            if ((Read-Ready $target 20000) -ne 'RESUMED') { throw 'Probe did not recover' }
            $after = Read-LimitResult '読み取り試験・復帰済み'
            if ($after.matched_count -ne 1 -or $after.truncated) { throw 'Missing updated label after recovery' }
            Write-Output 'PASS same host and same target returned the new label after recovery'
            if ($status -eq 504 -and !$stalled.ok -and $stalled.error.code -eq 'timeout' -and
                $stalled.error.retryable -eq $true -and $stalled.data.truncated -eq $true -and
                ($stalled.data.count -is [int] -or $stalled.data.count -is [long]) -and $stalled.data.count -ge 0) {
                Write-Output 'PASS 504 timeout, retryable=true, progress retained'
                return
            }
            if ($status -eq 200 -and $stalled.ok -and $stalled.data.truncated -eq $true) { return }
            throw 'Stalled read did not report a timeout or partial tree'
        }
        $deep = Read-LimitResult 'Layer '
        Write-Output "Depth: $($deep.matched_count) layers, $($deep.count) returned, truncated=$($deep.truncated)"
        if (!$deep.truncated -or $deep.matched_count -ne 32 -or $deep.count -ne 33) { throw 'Unexpected UI depth' }
        $target.StandardInput.WriteLine('list')
        if ((Read-Ready $target) -ne 'LIST') { throw 'Missing list' }
        $stopwatch = [Diagnostics.Stopwatch]::StartNew()
        $many = Read-LimitResult 'Row 2100'
        Write-Output "List: $($many.scanned_count) scanned, $($many.matched_count) matches, truncated=$($many.truncated), $($stopwatch.ElapsedMilliseconds) ms"
        if (!$many.truncated -or $many.scanned_count -lt 2 -or $many.scanned_count -gt 2000 -or
            $many.matched_count -ne 0 -or $many.count -ne 0) { throw 'Unexpected truncation metadata' }
        if ($many.scanned_count -lt 2000) { Write-Output 'Partial: time budget reached before element limit' }
        else { Write-Output 'PASS 2000-element limit before filtering, absent result marked incomplete' }
        return
    }
    $selected = @($layout.monitors | Where-Object monitor -eq $Monitor)
    if ($selected.Length -ne 1) { throw 'Requested monitor is unavailable' }
    $screen = $selected[0]
    Write-Output "Testing monitor $Monitor at ($($screen.x),$($screen.y)), $($screen.dpi) DPI"
    $target = Start-Child $probe @('--feedback-target', $title, "$($screen.x)", "$($screen.y)")
    if ((Read-Ready $target) -notmatch '^(\d+) (\d+)$') { throw 'Invalid target handles' }
    $formHandle = [long]$Matches[1]
    $buttonHandle = [long]$Matches[2]
    # Let the operator select the title bar when Windows declines activation.
    $deadline = [Environment]::TickCount64 + 35000
    while ([FeedbackPoint]::GetForegroundWindow().ToInt64() -ne $formHandle) {
        if ($target.HasExited -or [Environment]::TickCount64 -ge $deadline) {
            throw 'Fixture did not receive focus, no click sent'
        }
        Start-Sleep -Milliseconds 50
    }
    $label = 'WinCon test button'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $all = Invoke-WinCon 'ui' @{pid=$target.Id}
    $cold = $timer.ElapsedMilliseconds
    $original = Read-Button $all $label
    $timer.Restart()
    $filtered = Invoke-WinCon 'ui' @{title=$title; filter=@{text=$label; role='Button'; clickable=$true}}
    $warm = $timer.ElapsedMilliseconds
    $button = Read-Button $filtered $label
    $m = @($layout.monitors | Where-Object monitor -eq $button.monitor)
    $b = $button.bounds
    if (!$button.matched -or $filtered.matched_count -ne 1 -or $m.Length -ne 1 -or $button.monitor -ne $Monitor -or
        $button.monitor -ne $original.monitor -or $b.width -lt 16 -or $b.height -lt 16 -or
        ($b | ConvertTo-Json) -cne ($original.bounds | ConvertTo-Json)) { throw 'Inconsistent button' }
    Write-Output "PASS /ui PID $($all.count) nodes ($cold ms), by title filtered $($filtered.count) nodes ($warm ms), one button"
    $m = $m[0]
    $click = @{
        op='click'; count=1; button='left'; monitor=$m.monitor; width=$m.width; height=$m.height
        x=$b.x + ($b.width -shr 1); y=$b.y + ($b.height -shr 1); layout_fingerprint=$filtered.layout_fingerprint
        client_request_id=[guid]::NewGuid().ToString('N')
        post_capture=@{monitor=$m.monitor; x=$b.x; y=$b.y; width=$b.width; height=$b.height; delay_seconds=0.25; format='png'}
    }
    $previous = [FeedbackPoint+XY]::new()
    $center = [FeedbackPoint+XY]@{X=$m.x+$click.x; Y=$m.y+$click.y}
    if ($FromImage) {
        # Use only the button crop. Locate the yellow area in the returned image, not a fixed screen point.
        if ($target.HasExited -or [FeedbackPoint]::GetForegroundWindow().ToInt64() -ne $formHandle -or
            [FeedbackPoint]::WindowFromPhysicalPoint($center).ToInt64() -ne $buttonHandle) { throw 'Button unavailable' }
        $query = "monitor=$($m.monitor)&x=$($b.x)&y=$($b.y)&width=$($b.width)&height=$($b.height)&output_width=$($b.width -shr 1)"
        $before = Invoke-WebRequest -Uri "$base/screen?$query" -NoProxy -MaximumRedirection 0 -OperationTimeoutSeconds 10
        $click.capture_id = $before.Headers['X-MuseControl-Capture-Id'] -join ''
        if (!$click.capture_id -or $before.Headers['X-MuseControl-Layout-Fingerprint'] -notcontains $click.layout_fingerprint) {
            throw 'Capture geometry unavailable'
        }
        $source = [IO.MemoryStream]::new($before.Content)
        try {
            $crop = [Drawing.Bitmap]::new($source)
            try {
                $w = $crop.Width
                $h = $crop.Height
                if ($w -ne ($b.width -shr 1) -or $h -ge $b.height -or
                    $before.Headers['X-MuseControl-Width'] -notcontains "$w" -or
                    $before.Headers['X-MuseControl-Height'] -notcontains "$h") { throw 'Wrong scaled geometry' }
                $left = $w; $top = $h; $right = $bottom = -1; $hits = 0
                for ($y=0; $y -lt $h; $y++) {
                    for ($x=0; $x -lt $w; $x++) {
                        $pixel = $crop.GetPixel($x,$y)
                        if ($pixel.R -lt 190 -or $pixel.G -lt 145 -or $pixel.B -gt 110) { continue }
                        $hits++
                        $left = [Math]::Min($left,$x); $right = [Math]::Max($right,$x)
                        $top = [Math]::Min($top,$y); $bottom = [Math]::Max($bottom,$y)
                    }
                }
                if ($hits -lt $w*$h/4) { throw 'Expected yellow button not found, no click sent' }
                $click.width = $w; $click.height = $h
                $click.x = ($left+$right) -shr 1; $click.y = ($top+$bottom) -shr 1
                $center.X = $m.x+$b.x+[Math]::Floor(($click.x+0.5)*$b.width/$w)
                $center.Y = $m.y+$b.y+[Math]::Floor(($click.y+0.5)*$b.height/$h)
                Write-Output "PASS yellow button in ${w}x${h} crop, target ($($click.x),$($click.y))"
            } finally { $crop.Dispose() }
        } finally { $source.Dispose() }
    }
    if ($target.HasExited -or $server.HasExited) { throw 'Child exited, no click sent' }
    if (![FeedbackPoint]::GetPhysicalCursorPos([ref]$previous)) { throw 'Cursor unavailable, no click sent' }
    if ([FeedbackPoint]::GetForegroundWindow().ToInt64() -ne $formHandle) { throw 'Fixture lost focus, no click sent' }
    if ([FeedbackPoint]::WindowFromPhysicalPoint($center).ToInt64() -ne $buttonHandle) { throw 'Button obscured, no click sent' }
    $point = $center
    $result = Invoke-WinCon 'input' $click
    $capture = $result.post_capture.data
    if (!$result.sent -or !$result.post_capture.ok -or !$capture.capture_id) { throw 'Click or post-capture failed' }
    if ($FromImage) {
        $cursor = Invoke-WinCon 'input' @{op='cursor_position'}
        if ($cursor.monitor -ne $m.monitor -or $cursor.layout_fingerprint -ne $click.layout_fingerprint -or
            $cursor.x+$m.x -ne $center.X -or $cursor.y+$m.y -ne $center.Y) { throw 'Unexpected cursor position' }
        Write-Output "PASS cursor at expected button offset ($($cursor.x-$b.x),$($cursor.y-$b.y))"
    }
    # The title bar also exposes buttons. Measure that ambiguity without using it to select a target.
    $buttons = Invoke-WinCon 'ui' @{pid=$target.Id; filter=@{role='Button'}}
    $after = Invoke-WinCon 'ui' @{pid=$target.Id; filter=@{role='Button';text='WinCon clicks 1'}}
    $changed = Read-Button $after 'WinCon clicks 1'
    if (!$changed.matched -or $after.matched_count -ne 1 -or !$button.automation_id -or
        $changed.automation_id -cne $button.automation_id) {
        throw 'Unexpected button after input'
    }
    Write-Output "PASS one click confirmed via /ui label, role alone $($buttons.matched_count) matches, with text 1"
    $image = Invoke-WebRequest -Uri "$base/screen?monitor=$($m.monitor)&capture_id=$($capture.capture_id)" -NoProxy -MaximumRedirection 0 -OperationTimeoutSeconds 10
    $stream = [IO.MemoryStream]::new($image.Content)
    try {
        $bitmap = [Drawing.Bitmap]::new($stream)
        try {
            $color = $bitmap.GetPixel(8,8)
            if ($bitmap.Width -ne $b.width -or $bitmap.Height -ne $b.height -or
                $bitmap.RawFormat.Guid -ne [Drawing.Imaging.ImageFormat]::Png.Guid -or
                $color.G -lt 110 -or $color.G -lt 1.5*$color.R -or $color.G -lt 1.5*$color.B) {
                throw 'Unexpected post-click image or color'
            }
            Write-Output "PASS retained button PNG $($bitmap.Width)x$($bitmap.Height) green"
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
} finally {
    $current = [FeedbackPoint+XY]::new()
    if ($null -ne $point -and [FeedbackPoint]::GetPhysicalCursorPos([ref]$current) -and
        $current.X -eq $point.X -and $current.Y -eq $point.Y) {
        Write-Output "Cursor restored: $([FeedbackPoint]::SetPhysicalCursorPos($previous.X,$previous.Y))"
    }
    try { Close-Child $target } finally { Close-Child $server }
    if (Get-Listener) { throw '18767 still in use' }
    Write-Output 'PASS children exited and 18767 released'
}
