# Opt-in live test. The operator signals readiness with Shift in our own window.
if (!$Integrated -or $DeviceCheck -ne 'ReleasePad' -or $fixture.Path -ne $fixtureExe -or
    !$initial.hwnd -or !$initial.pad -or $server.Path -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-App.ps1 -Integrated -DeviceCheck ReleasePad.'
}
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ReleasePoint {
    [StructLayout(LayoutKind.Sequential)] public struct XY { public int X, Y; }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPhysicalPoint(XY p);
    [DllImport("user32.dll")] public static extern bool GetPhysicalCursorPos(out XY p);
    [DllImport("user32.dll")] public static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
'@
function Start-PadRequest($Body) {
    $content = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Depth 6 -Compress),[Text.Encoding]::UTF8,'application/json')
    $http.PostAsync('/input',$content)
}
$layout = Get-TestData '/screen/monitors'
$null = Read-TestResponse (Start-PadRequest @{op='cursor_position'}) ''
$reset = @{op='release_all'}
$idle = (Read-TestResponse (Start-PadRequest $reset) '').data
Assert-Test (!$idle.interrupted -and !$idle.remaining_count -and !$idle.released_count) 'Unexpected initial state'
$fixture.StandardInput.WriteLine('arm')
Assert-Test ((Read-ReplyLine $fixture) -eq 'ARMED') 'Fixture not armed'
Write-Output 'READY select the title bar and hold Shift for one second'
$signal = $fixture.StandardOutput.ReadLineAsync()
if (!$signal.Wait(120000) -or !$signal.Result) { throw 'UNVERIFIED no Shift in test window, no input sent' }
$pad = $signal.Result | ConvertFrom-Json
$m = @($layout.monitors | Where-Object { $pad.x-60 -ge $_.x -and $pad.x+60 -lt $_.x+$_.width -and
    $pad.y -ge $_.y -and $pad.y -lt $_.y+$_.height })
Assert-Test ($m.Count -eq 1) 'Pad crosses monitor boundaries'
$m = $m[0]
$request = @{op='sequence';monitor=$m.monitor;width=$m.width;height=$m.height;layout_fingerprint=$layout.layout_fingerprint
    steps=@(@{op='drag';x=($pad.x-60-$m.x);y=($pad.y-$m.y);to_x=($pad.x+60-$m.x);to_y=($pad.y-$m.y);button='left'},
        @{op='move';x=($pad.x+60-$m.x);y=($pad.y-$m.y)})}
$original = [ReleasePoint+XY]::new()
Assert-Test ([ReleasePoint]::GetPhysicalCursorPos([ref]$original)) 'Cursor position unavailable'
foreach ($dx in -60,0,60) {
    $p = [ReleasePoint+XY]@{ X=$pad.x+$dx;Y=$pad.y }
    Assert-Test ([ReleasePoint]::WindowFromPhysicalPoint($p).ToInt64() -eq $initial.pad) 'Pad is obscured'
}
Assert-Test (!$fixture.HasExited -and !$server.HasExited -and
    [ReleasePoint]::GetForegroundWindow().ToInt64() -eq $initial.hwnd) 'Fixture lost focus'
$pending = Start-PadRequest $request
try {
    try {
        $down = Read-ReplyLine $fixture
    } finally {
        $released = (Read-TestResponse (Start-PadRequest $reset) '').data
    }
    $reply = Read-TestResponse $pending busy
    $up = Read-ReplyLine $fixture
    $end = Read-ReplyLine $fixture
    Write-Output "Events $down -> $up -> $end, interrupted=$($released.interrupted) released=$($released.released_count) remaining=$($released.remaining_count)"
    Assert-Test ($down -eq 'DOWN_SHIFT' -and $up -eq 'UP_SHIFT' -and $end -eq 'FINISHED' -and
        $released.interrupted -and $released.released_count -eq 1 -and $released.remaining_count -eq 0 -and
        $reply.data.reason -eq 'release_all' -and $reply.data.partial -and $reply.data.executed_count -eq 0 -and
        $reply.data.failed_index -eq 0) 'Physical Shift or drag cancellation not verified'
    $again = (Read-TestResponse (Start-PadRequest $reset) '').data
    Assert-Test (!$again.interrupted -and !$again.remaining_count -and !$again.released_count) 'Input remained held'
    Write-Output 'PASS real interrupted drag, Shift preserved, subsequent step skipped, second release empty'
} finally {
    if (!$pending.IsCompleted) { $null = Read-TestResponse (Start-PadRequest $reset) '' }
    Assert-Test ([ReleasePoint]::SetPhysicalCursorPos($original.X,$original.Y)) 'Cursor restoration failed'
    $after = [ReleasePoint+XY]::new()
    Assert-Test ([ReleasePoint]::GetPhysicalCursorPos([ref]$after) -and $after.X -eq $original.X -and
        $after.Y -eq $original.Y) 'Cursor moved during restoration'
    Write-Output 'PASS physical cursor restored'
}
