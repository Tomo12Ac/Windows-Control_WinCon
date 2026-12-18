# Called by Test-App.ps1 with its own integrated host, hidden form and headless fixture.
if (!$IdentityChecks -or !$Integrated -or $fixture.Path -ne $fixtureExe -or $headless.Path -ne $fixtureExe) {
    throw 'Use Test-App.ps1 -Integrated -IdentityChecks.'
}
$record = [ordered]@{
    observed_utc = [datetime]::UtcNow.ToString('o')
    dll_sha256 = (Get-FileHash -LiteralPath "$stage\Bin\WinCon.dll").Hash
    server_pid = $server.Id
    fixture_pid = $fixture.Id
    pid_reuse = 'not_observed'
    hwnd_reuse = 'not_observed'
    windows = [Collections.Generic.List[object]]::new()
    processes = [Collections.Generic.List[object]]::new()
}

# Compare the complete native value, including its generation. A different HWND
# demonstrates ordinary invalidation only. Never count it as a reuse success.
$handles = @{}
$state = $initial
$previous = $null
for ($i = 0; $i -le 32; $i++) {
    if ($i) { $state = Invoke-Fixture recreate }
    Assert-Test ($state.hwnd -and !$state.visible -and !$state.foreground) 'Expected a hidden fixture'
    $window = Get-MainTestWindow
    Assert-Test ($window.window_id -and !$window.is_visible) 'Missing hidden window identity'
    $key = [long]$state.hwnd
    $old = $handles[$key]
    $row = [ordered]@{ hwnd=$key; window_id=$window.window_id }
    $record.windows.Add($row)
    if ($previous) { Assert-Test ($window.window_id -cne $previous) 'Recreation retained the previous window_id' }
    if ($old -or $i -eq 1) {
        $stale = if ($old) { $old } else { $previous }
        $null = Invoke-App @{op='status';window_id=$stale} not_found
        $live = Invoke-App @{op='status';window_id=$window.window_id}
        Assert-Test ($live.process_id -eq $fixture.Id) 'Current window identity did not resolve'
        $row.stale_window_id = $stale
        $row.stale_status = 404
        $row.resolved_pid = $live.process_id
    }
    if ($old) {
        $null = Invoke-App @{op='resize_window';window_id=$old;width=392;height=206} not_found
        $after = Invoke-Fixture state
        Assert-Test ($after.hwnd -eq $key -and $after.width -eq $state.width -and $after.height -eq $state.height -and
            !$after.visible -and !$after.foreground) 'Stale window request changed the fixture'
        $record.hwnd_reuse = 'old_status_and_resize_404'
        break
    }
    $handles[$key] = $previous = $window.window_id
}
Write-Output "Window recreation and stale lookup verified. Same HWND: $($record.hwnd_reuse), $($record.windows.Count) samples"

# Keep only the OS-issued PID and the exact UTC start returned by WinCon. Release
# the process handle before starting the next child so the PID can be recycled.
$starts = @{}
$budget = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 96 -and $budget.Elapsed.TotalSeconds -lt 12; $i++) {
    if ($i) {
        $headless = Start-OwnedChild $fixtureExe @('--headless')
        Assert-Test ((Read-ReplyLine $headless) -eq 'READY') 'Missing headless fixture'
    }
    $id = $headless.Id
    $live = Invoke-App @{op='status';process_id=$id}
    Assert-Test (!$headless.HasExited -and $headless.Path -eq $fixtureExe -and $live.process_id -eq $id -and
        $live.started_at -ceq $headless.StartTime.ToUniversalTime().ToString('o') -and $live.windows.Count -eq 0) 'Unexpected current fixture'
    $record.processes.Add([ordered]@{ process_id=$id; started_at=$live.started_at })
    if ($starts.ContainsKey($id)) {
        $stale = @{process_id=$id;started_at=$starts[$id]}
        Assert-Test ($live.started_at -cne $stale.started_at) 'Same generation observed twice'
        $null = Invoke-App (@{op='status'} + $stale) not_found
        $null = Invoke-App (@{op='wait_exit';timeout_ms=0} + $stale) not_found
        $null = Invoke-App (@{op='close'} + $stale) not_found
        $current = @{process_id=$id;started_at=$live.started_at}
        $null = Invoke-App (@{op='wait_exit';timeout_ms=0} + $current) timeout
        $null = Invoke-App (@{op='close'} + $current) not_supported
        Assert-Test (!$headless.HasExited -and (Invoke-App (@{op='status'} + $current)).started_at -ceq $live.started_at) 'New generation affected'
        $record.pid_reuse = 'old_status_wait_and_close_404'
        break
    }
    $starts[$id] = $live.started_at
    $child = $headless
    $headless = $null
    Close-OwnedChild $child
}
Write-Output "Same PID: $($record.pid_reuse), $($record.processes.Count) samples"
$save = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
$evidence = Join-Path $save ('app-identity-' + [guid]::NewGuid().ToString('N') + '.json')
$record | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $evidence -NoClobber -Encoding utf8
Write-Output $evidence
& "$PSScriptRoot\Test-AppIdentityEvidence.ps1" -Evidence $evidence -Scope V2
