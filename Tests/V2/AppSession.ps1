# No lock, disconnection, real input or desktop changes are initiated by this test.
# Only the operator can change the session. The fixture opens without activation.
if (!$Integrated -or !$SessionCheck -or $fixture.Path -ne $fixtureExe -or $server.Path -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-App.ps1 -Integrated -SessionCheck ready, locked or disconnected.'
}
function Wait-AppSession([string]$Expected) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $hits = 0
    do {
        if ((Get-TestData '/health').session_state -eq $Expected) {
            if (++$hits -ge 3) { return }
        } else { $hits = 0 }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 180)
    throw "Did not observe session $Expected"
}
function Assert-AppReadable([string]$State) {
    $listed = (Invoke-App @{op='list';process_name='WinConStage2Fixture'}).apps
    $entry = @($listed | Where-Object process_id -eq $fixture.Id)
    $current = Invoke-App @{op='status';process_id=$fixture.Id;started_at=$started}
    Assert-Test ($entry.Count -eq 1 -and $entry[0].started_at -ceq $started -and $current.started_at -ceq $started -and
        $current.process_id -eq $fixture.Id -and $windowId -cin $current.windows.window_id -and
        $windowId -cin $entry[0].windows.window_id -and (Get-TestData '/health').session_state -eq $State) "Fixture lost in $State"
}
function Assert-FixtureResize([int]$Width,[int]$Height,[switch]$Inactive) {
    $before = Invoke-Fixture state
    Assert-Test ($before.visible -and $before.hwnd -eq $initial.hwnd) 'Fixture hidden or replaced before resize'
    if ($Inactive) { Assert-Test (!$before.foreground) 'Expected an inactive window' }
    $resized = Invoke-App @{op='resize_window';window_id=$windowId;width=$Width;height=$Height}
    $after = Invoke-Fixture state
    Assert-Test ($after.hwnd -eq $initial.hwnd -and $after.visible -and
        $after.width -eq $Width -and $after.height -eq $Height -and
        $resized.bounds.width -eq $Width -and $resized.bounds.height -eq $Height) 'Resize did not match the fixture'
    if ($Inactive) { Assert-Test (!$after.foreground) 'Resize activated the fixture' }
}

$started = $fixture.StartTime.ToUniversalTime().ToString('o')
$windowId = (Get-MainTestWindow).window_id
if ($SessionCheck -eq 'ready') {
    # Only the process hosting this test, never a system process or production V1.
    $self = Invoke-App @{op='status';process_id=$server.Id}
    Assert-Test ($self.is_protected -eq $true -and $self.process_id -eq $server.Id -and
        $self.started_at -ceq $server.StartTime.ToUniversalTime().ToString('o')) 'Test host was not identified as protected'
    $refused = Read-TestResponse (Send-AppAsync @{op='close';process_id=$server.Id;started_at=$self.started_at}) forbidden
    Assert-Test ($refused.error.retryable -eq $false -and !$server.HasExited) 'Protected close should be non-retryable'
    Write-Output 'PASS test host self-protection, 403 forbidden without retry'
    Assert-AppReadable ready
    Assert-FixtureResize ($initial.width+12) ($initial.height+8) -Inactive
    Assert-FixtureResize $initial.width $initial.height -Inactive
    Write-Output 'PASS inactive list, status and resize, original size restored without activation'
    return
}

if ($health.session_state -eq 'ready') {
    Assert-AppReadable ready
    Write-Output "READY for manual $SessionCheck"
} else {
    Write-Output "Session already $SessionCheck"
}
Wait-AppSession $SessionCheck
Assert-AppReadable $SessionCheck
$change = @{op='resize_window';window_id=$windowId;width=($initial.width+24);height=($initial.height+16)}
$null = Invoke-App $change locked
$state = Invoke-Fixture state
Assert-Test ($state.hwnd -eq $initial.hwnd -and $state.width -eq $initial.width -and $state.height -eq $initial.height -and
    (Get-TestData '/health').session_state -eq $SessionCheck) 'Session or fixture changed during the rejection test'
Write-Output "PASS $SessionCheck list and status, resize returned 423 locked, size unchanged"
Wait-AppSession ready
Assert-AppReadable ready
$state = Invoke-Fixture state
Assert-Test ($state.width -eq $initial.width -and $state.height -eq $initial.height) 'Resize was deferred across the session change'
Write-Output "Recovered fixture foreground=$($state.foreground), visible=$($state.visible)"
Assert-FixtureResize $change.width $change.height
Assert-FixtureResize $initial.width $initial.height
Write-Output "PASS recovered from $SessionCheck in the same host, no deferred resize, new resize successful"
