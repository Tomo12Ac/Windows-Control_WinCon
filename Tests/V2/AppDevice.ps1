# Invoked by Test-App with a dedicated host. No automatic display settings changes.
if (!$Integrated -or !$DeviceCheck -or $fixture.Path -ne $fixtureExe -or $server.Path -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-App.ps1 -Integrated -DeviceCheck.'
}
if ($DeviceCheck -eq 'HandleReuse') {
    $old = Get-MainTestWindow
    Assert-Test ($initial.hwnd -and $old.window_id -and !$old.is_visible -and $old.title -ceq 'WinCon Stage2 Reuse') 'No initial hidden window'
    $fixture.StandardInput.WriteLine('cycle')
    $cycled = $fixture.StandardOutput.ReadLineAsync()
    Assert-Test ($cycled.Wait(110000) -and $cycled.Result) 'No window cycle result'
    $next = $cycled.Result | ConvertFrom-Json
    Write-Output "Hidden window HWND $($initial.hwnd) -> $($next.hwnd), $($next.cycles) recreations in $($next.ms) ms"
    if (!$next.cycles -or $initial.hwnd -ne $next.hwnd) { throw 'UNVERIFIED the complete native HWND did not repeat.' }
    $new = Get-MainTestWindow
    Assert-Test ($new.window_id -and $new.window_id -cne $old.window_id -and !$new.is_visible) 'Stale identity was reused'
    $null = Invoke-App @{op='status';window_id=$old.window_id} not_found
    $null = Invoke-App @{op='resize_window';window_id=$old.window_id;width=392;height=206} not_found
    $live = Invoke-App @{op='status';window_id=$new.window_id}
    $after = Get-MainTestWindow
    Assert-Test ($live.process_id -eq $fixture.Id -and $after.window_id -ceq $new.window_id -and
        $after.bounds.width -eq 160 -and $after.bounds.height -eq 90 -and !$after.is_visible) 'New window affected'
    Write-Output "PASS same HWND, stale status and resize both 404, new ID intact, PID $($fixture.Id)"
    return
}
if ($DeviceCheck -eq 'Protection') {
    $observer = "$root\Work-V2\ScreenHarness\Bin-V2\Bin\WinCon.exe"
    $before = Invoke-Fixture state
    & $observer --protected-fixture-check $fixture.Id
    Assert-Test ($LASTEXITCODE -eq 0 -and !$fixture.HasExited) "Dedicated protection check failed ($LASTEXITCODE)"
    $after = Invoke-Fixture state
    $outside = Invoke-App @{op='status';process_id=$fixture.Id}
    Assert-Test ($before.hwnd -eq $after.hwnd -and $before.closeRequests -eq 0 -and $after.closeRequests -eq 0 -and
        $outside.is_protected -eq $false) 'Fixture received a close or live protection rules changed'
    # Read-only. Never send a close request to a system or connectivity process.
    $clients = @(Get-Process -Name tailscale-ipn -ErrorAction SilentlyContinue |
        Where-Object SessionId -eq $server.SessionId)
    if (!$clients.Count) { throw 'UNVERIFIED no Tailscale UI process in this session.' }
    $listed = (Invoke-App @{op='list';process_name='tailscale-ipn'}).apps
    foreach ($client in $clients) {
        $start = $client.StartTime.ToUniversalTime().ToString('o')
        $entry = @($listed | Where-Object process_id -eq $client.Id)
        $observed = Invoke-App @{op='status';process_id=$client.Id;started_at=$start}
        Assert-Test ($entry.Count -eq 1 -and $entry[0].started_at -ceq $start -and
            $entry[0].is_protected -eq $true -and $observed.is_protected -eq $true -and
            $observed.process_name -eq 'tailscale-ipn' -and !$client.HasExited) 'Unexpected Tailscale classification'
    }
    Write-Output "PASS Tailscale UI process protected in both list/status, count=$($clients.Count), no mutation"
    return
}
if ($DeviceCheck -eq 'Elevated') {
    $me = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    Assert-Test (!$me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'Expected a non-elevated tester'
    # Only the self-closing, noninteractive test form requests elevation. No WinCon host is elevated.
    $start = [Diagnostics.ProcessStartInfo]::new($fixtureExe)
    $start.UseShellExecute = $true
    $start.Verb = 'runas'
    $start.WorkingDirectory = Split-Path -Parent $fixtureExe
    $start.ArgumentList.Add('--elevated-check')
    $test = [Diagnostics.Process]::Start($start)
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 160
            $entries = @((Invoke-App @{op='list';process_name='WinConStage2Fixture'}).apps |
                Where-Object process_id -eq $test.Id)
            $readyWindow = @($entries.windows | Where-Object { $_.title -ceq 'WinCon Stage2 Elevated' -and $_.is_visible })
        } while (!$readyWindow.Count -and $timer.Elapsed.TotalSeconds -lt 6)
        Assert-Test ($entries.Count -eq 1 -and $readyWindow.Count -eq 1 -and $readyWindow[0].window_id -and
            $entries[0].is_protected -eq $false -and !$test.HasExited) 'Expected one elevated, non-protected test window'
        $r = Read-TestResponse (Send-AppAsync @{op='close';window_id=$readyWindow[0].window_id}) forbidden
        Start-Sleep -Milliseconds 300
        Assert-Test ($r.error.retryable -eq $false -and !$test.HasExited -and
            (Invoke-App @{op='status';window_id=$readyWindow[0].window_id}).process_id -eq $test.Id) 'Unexpected elevated target response'
        Write-Output "PASS PID $($test.Id) elevated fixture, close forbidden 403, retryable=false, still present"
    } finally {
        try { if (!$test.WaitForExit(16000)) { throw 'Elevated test form did not exit on its own.' } }
        finally { $test.Dispose() }
    }
    Write-Output 'PASS elevated test form exited on its own'
    return
}
if ($DeviceCheck -in 'Calculator','CalculatorHost') {
    # Opt-in test of the installed Microsoft Store package, never a pre-existing calculator.
    $observer = "$root\Work-V2\ScreenHarness\Bin-V2\Bin\WinCon.exe"
    if ($DeviceCheck -eq 'CalculatorHost' -and !(Test-Path -LiteralPath $observer -PathType Leaf)) {
        throw 'Build ScreenHarness first.'
    }
    $package = Get-AppxPackage -Name Microsoft.WindowsCalculator
    Assert-Test ($package.PackageFamilyName -eq 'Microsoft.WindowsCalculator_8wekyb3d8bbwe' -and
        (Get-AppxPackageManifest $package).Package.Applications.Application.Executable -eq 'CalculatorApp.exe') 'Unexpected calculator package'
    if (Get-Process -Name CalculatorApp,Calculator,calc -ErrorAction SilentlyContinue) {
        throw 'UNVERIFIED calculator already running. No action taken.'
    }
    $started = [datetime]::UtcNow
    $launcher = [Diagnostics.Process]::Start("$env:SystemRoot\System32\calc.exe")
    $launcher.Dispose()
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 100
        $matches = @(Get-Process -Name CalculatorApp -ErrorAction SilentlyContinue | Where-Object SessionId -eq $server.SessionId)
    } while (!$matches.Count -and $clock.Elapsed.TotalSeconds -lt 10)
    Assert-Test ($matches.Count -eq 1 -and $matches[0].Path -eq "$($package.InstallLocation)\CalculatorApp.exe" -and
        $matches[0].StartTime.ToUniversalTime() -ge $started) 'Cannot identify the new Calculator process'
    $calc = $matches[0]
    $generation = @{process_id=$calc.Id;started_at=$calc.StartTime.ToUniversalTime().ToString('o')}
    $ready = Invoke-App (@{op='wait_ready';timeout_ms=8000} + $generation)
    $window = @($ready.windows | Where-Object is_visible)
    Assert-Test ($window.Count -eq 1 -and $window[0].window_id) 'Expected a single Calculator window'
    $id = $window[0].window_id
    $listed = @((Invoke-App @{op='list';process_name='CalculatorApp'}).apps)
    $status = Invoke-App @{op='status';window_id=$id}
    Assert-Test ($listed.Count -eq 1 -and $listed[0].process_id -eq $calc.Id -and $id -cin $listed[0].windows.window_id -and
        $status.process_id -eq $calc.Id -and $status.started_at -ceq $generation.started_at -and
        $status.is_protected -eq $false) 'Calculator app host was not resolved to its package process'
    Write-Output "PASS Microsoft.WindowsCalculator $($package.Version) PID $($calc.Id) list, status, wait_ready"
    if ($DeviceCheck -eq 'CalculatorHost') {
        & $observer --calculator-check $calc.Id
        Assert-Test ($LASTEXITCODE -eq 0) "UNVERIFIED Calculator identity, observer returned $LASTEXITCODE"
    } else {
        $focusResult = (Send-AppAsync @{op='focus';window_id=$id}).GetAwaiter().GetResult()
        try {
            $result = $focusResult.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            $focusCode = [int]$focusResult.StatusCode
        } finally { $focusResult.Dispose() }
    }
    $check = Invoke-App @{op='status';window_id=$id}
    $current = @($check.windows | Where-Object window_id -CEQ $id)
    Assert-Test ($current.Count -eq 1 -and $current[0].is_visible -and !$calc.HasExited -and
        $check.process_id -eq $calc.Id -and $check.started_at -ceq $generation.started_at) 'Calculator identity changed'
    if ($DeviceCheck -eq 'Calculator') {
        $focused = $focusCode -eq 200 -and $result.ok -and $result.data.focused -and $current[0].is_foreground
        $refused = $focusCode -eq 403 -and $result.error.code -eq 'forbidden' -and
            $result.error.retryable -eq $false -and $result.data.focused -eq $false -and !$current[0].is_foreground
        Write-Output "Calculator focus HTTP $focusCode foreground=$($current[0].is_foreground)"
    }
    $wait = Send-AppAsync (@{op='wait_exit';timeout_ms=5500} + $generation)
    Start-Sleep -Milliseconds 150
    Assert-Test (!$wait.IsCompleted -and !$calc.HasExited) 'Unexpected exit before close'
    $close = Invoke-App @{op='close';window_id=$id}
    Assert-Test $close.accepted 'Normal Calculator close not accepted'
    $reply = Read-TestResponse $wait ($calc.HasExited -or $calc.WaitForExit(6000) ? '' : 'timeout')
    if ($reply.ok) {
        Assert-Test ($reply.data.exited -and $calc.HasExited) 'Reported exit without actual exit'
        Write-Output "PASS Calculator normal close and confirmed exit, $($reply.data.elapsed_ms) ms"
    } else {
        $after = Invoke-App (@{op='status'} + $generation)
        Assert-Test (!$calc.HasExited -and !@($after.windows | Where-Object is_visible).Count) 'Unexpected state after normal close'
        Write-Output 'PASS window closed, process still present, wait_exit correctly timed out'
    }
    if ($DeviceCheck -eq 'Calculator') {
        Assert-Test ($focused -or $refused) 'Calculator focus response and foreground disagree'
    }
    return
}
if ($DeviceCheck -eq 'LayoutChange') {
    # A 2:1 crop and an unrepresentable delta force preflight to stop before any input.
    # A present ID reaches the overflow check. A stale ID fails the earlier geometry check.
    function Assert-Geometry($Layout, $Id, [string]$Expected) {
        $body = @{op='sequence';steps=@(@{op='move_relative';dx=[int]::MaxValue;dy=0;monitor=0
            width=8;height=8;capture_id=$Id;layout_fingerprint=$Layout.layout_fingerprint})}
        $content = [Net.Http.StringContent]::new(($body | ConvertTo-Json -Depth 5),[Text.Encoding]::UTF8,'application/json')
        try { $r = Read-TestResponse ($http.PostAsync('/input',$content)) invalid_request }
        finally { $content.Dispose() }
        Assert-Test ($r.data.executed_count -eq 0 -and $r.data.partial -eq $false -and
            $r.error.message -ceq $Expected) "Unexpected preflight: $($r.error.message)"
    }
    function Get-Geometry($Layout) {
        $frame = $http.GetAsync('/screen?monitor=0&x=160&y=182&width=16&height=16&output_width=8').GetAwaiter().GetResult()
        try {
            Assert-Test ($frame.IsSuccessStatusCode -and ($frame.Headers.GetValues('X-MuseControl-Layout-Fingerprint') -join '') -ceq
                $Layout.layout_fingerprint) 'Capture layout changed'
            $id = $frame.Headers.GetValues('X-MuseControl-Capture-Id') -join ''
            Assert-Geometry $Layout $id 'Invalid relative offset.'
            return $id
        } finally { $frame.Dispose() }
    }
    $w = Get-MainTestWindow
    $null = Invoke-App @{op='move_window';window_id=$w.window_id;x=120;y=140}
    $before = Get-TestData '/screen/monitors'
    $old = Get-Geometry $before
    $age = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Write-Output "READY for manual change, DPI $($before.monitors.dpi -join ',')"
    do {
        Start-Sleep -Milliseconds 400
        $now = Get-TestData '/screen/monitors'
        if ($now.layout_fingerprint -cne $before.layout_fingerprint) { break }
        if ($age.Elapsed.TotalSeconds -gt 20) { $old = Get-Geometry $before; $age.Restart() }
    } while ($timer.Elapsed.TotalMinutes -lt 4)
    Assert-Test ($now.monitors[0].dpi -ne $before.monitors[0].dpi -and $age.Elapsed.TotalSeconds -lt 30) 'UNVERIFIED primary DPI change'
    Assert-Geometry $now $old 'Invalid capture geometry.'
    $new = Get-Geometry $now
    Assert-Test ($new -cne $old) 'Capture ID reused'
    Write-Output "PASS DPI $($now.monitors.dpi -join ',') old ID invalid after $($age.ElapsedMilliseconds) ms, new ID recognized, zero steps sent"
    return
}
if ($DeviceCheck -notin 'Display','Minimum') { throw 'Unexpected device check' }
$layout = Get-TestData '/screen/monitors'
$windowId = (Get-MainTestWindow).window_id
function Invoke-DisplayOperation([hashtable]$Body) {
    try { Invoke-App ($Body + @{window_id=$windowId}) }
    catch {
        $s = Invoke-Fixture state
        throw "$($Body.op) $($Body | ConvertTo-Json -Compress) $($_.Exception.Message) observed=$($s.x),$($s.y) $($s.width)x$($s.height) dpi=$($s.dpi)"
    }
}
if ($DeviceCheck -eq 'Minimum') {
    $null = Invoke-DisplayOperation @{op='resize_window';width=540;height=304}
    $request = @{op='resize_window';window_id=$windowId;width=1;height=1}
    $system = (Invoke-App $request).bounds
    $null = Invoke-Fixture stall
    $hung = Read-TestResponse (Send-AppAsync $request) timeout
    $same = Invoke-Fixture state
    Assert-Test ($hung.error.code -eq 'timeout' -and $same.width -eq $system.width -and
        $same.height -eq $system.height) 'A stalled window was accepted as responsive'
    $again = (Invoke-App $request).bounds
    Assert-Test ($again.width -eq $system.width -and $again.height -eq $system.height) 'Responsive minimum-size replay failed'
    Write-Output "PASS unchanged $($system.width)x$($system.height) at system minimum, stalled 504, responsive 200"
    $null = Invoke-DisplayOperation @{op='resize_window';width=540;height=304}
    $null = Invoke-Fixture minimum
    $null = Invoke-Fixture pause
    $task = Send-AppAsync $request
    Start-Sleep -Milliseconds 180
    Assert-Test (!$task.IsCompleted) 'Unchanged window was accepted while paused'
    $tiny = (Read-TestResponse $task '').data
    $s = Invoke-Fixture state
    Assert-Test ($s.width -eq 320 -and $s.height -eq 180 -and $tiny.bounds.width -eq $s.width -and
        $tiny.bounds.height -eq $s.height) 'Minimum size override did not match actual size'
    $null = Invoke-DisplayOperation @{op='resize_window';width=475;height=275}
    $one = Invoke-DisplayOperation @{op='resize_window';width=1;height=245}
    Assert-Test ($one.bounds.width -eq 320 -and $one.bounds.height -eq 245) 'Unexpected one-axis adjustment'
    Write-Output 'PASS delayed resize, no early success, 320x180 minimum and 320x245 single-axis result'
    return
}
$dpi = @($layout.monitors.dpi | Sort-Object -Unique)
Write-Output "API monitor DPI $($layout.monitors.dpi -join ',')"
foreach ($m in @($layout.monitors) + @($layout.monitors[0])) {
    $x = $m.x + 120
    $y = $m.y + 140
    $move = Invoke-DisplayOperation @{op='move_window';x=$x;y=$y}
    $size = Invoke-DisplayOperation @{op='resize_window';width=540;height=304}
    $s = Invoke-Fixture state
    Write-Output "Monitor $($m.monitor) actual=$($s.x),$($s.y) $($s.width)x$($s.height) dpi=$($s.dpi)"
    Assert-Test ($s.hwnd -eq $initial.hwnd -and $s.dpi -eq $m.dpi -and $s.x -eq $x -and $s.y -eq $y -and
        $s.x -eq $move.bounds.x -and $s.y -eq $move.bounds.y -and $s.width -eq 540 -and $s.height -eq 304 -and
        $s.width -eq $size.bounds.width -and $s.height -eq $size.bounds.height) 'Window DPI or physical bounds differ'
}
if ($dpi.Count -lt 2) { throw 'UNVERIFIED all displays have the same DPI' }
Write-Output 'PASS actual mixed DPI and physical coordinates including the return to primary'
$failedMinimum = $false
foreach ($m in $layout.monitors) {
    $null = Invoke-DisplayOperation @{op='move_window';x=($m.x+120);y=($m.y+140)}
    $null = Invoke-DisplayOperation @{op='resize_window';width=540;height=304}
    try {
        $tiny = Invoke-DisplayOperation @{op='resize_window';width=1;height=1}
        $s = Invoke-Fixture state
        Assert-Test ($tiny.bounds.width -eq $s.width -and $tiny.bounds.height -eq $s.height) 'Incorrect minimum size'
        Write-Output "PASS monitor $($m.monitor) minimum $($s.width)x$($s.height) dpi=$($s.dpi)"
    } catch { Write-Warning $_.Exception.Message; $failedMinimum = $true }
    $null = Invoke-DisplayOperation @{op='resize_window';width=540;height=304}
}
if ($failedMinimum) { throw 'Minimum-size check failed.' }
