#Requires -Version 7.5
# This script starts only its own local fixture and Bin-V2. No production listener or process is queried.
[CmdletBinding()]
param([ValidateRange(0,180)][int] $InspectSeconds = 0, [switch] $VirtualDesktop, [switch] $Protected,
    [switch] $Integrated, [switch] $WaitChecks, [switch] $IdentityChecks,
    [ValidateSet('ready','locked','disconnected')][string] $SessionCheck,
    [ValidateSet('Display','Minimum','LayoutChange','Protection','Calculator','CalculatorHost','Elevated','HandleReuse','ReleasePad')][string] $DeviceCheck)
$ErrorActionPreference = 'Stop'
if ($DeviceCheck -and (!$Integrated -or $SessionCheck -or $WaitChecks -or $IdentityChecks -or $InspectSeconds)) {
    throw 'Use -Integrated -DeviceCheck separately from other checks.'
}
if ($SessionCheck -and (!$Integrated -or $WaitChecks -or $IdentityChecks -or $InspectSeconds)) {
    throw 'Use -Integrated -SessionCheck separately from other checks.'
}
if ($IdentityChecks -and (!$Integrated -or $WaitChecks -or $InspectSeconds)) {
    throw 'Use -Integrated -IdentityChecks separately from interactive and waiting checks.'
}
if ($WaitChecks -and !$Integrated) { throw 'Use -Integrated for the stage 9 waiting checks.' }
if ($Integrated -and ($VirtualDesktop -or $Protected)) { throw 'Use the dedicated local mode for these checks.' }
if ($Integrated -and (Get-Process -Name WinConStage2Fixture -ErrorAction SilentlyContinue)) { throw 'A different fixture is running.' }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = "$root\Bin-V2"
$fixtureExe = "$root\Work-V2\AppFixture\WinConStage2Fixture.exe"
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 18767) {
    throw '18767 in use'
}
function Start-OwnedChild([string]$File,[string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.WorkingDirectory = Split-Path -Parent $File
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $info.Environment['TEMP'] = [IO.Directory]::CreateDirectory("$stage\Work\Temp").FullName
    $info.Environment['TMP'] = $info.Environment['TEMP']
    [Diagnostics.Process]::Start($info)
}
function Read-ReplyLine($Child) {
    $line = $Child.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000) -or !$line.Result) { throw "Missing fixture/host reply PID $($Child.Id)." }
    $line.Result
}
function Invoke-Fixture([string]$Command) {
    $fixture.StandardInput.WriteLine($Command)
    Read-ReplyLine $fixture | ConvertFrom-Json
}
function Assert-Test($Condition, [string]$Description) {
    if (!$Condition) { throw $Description }
}
function Send-AppAsync($Body) {
    $json = ConvertTo-Json -Compress -Depth 6 -InputObject $Body
    $content = [Net.Http.StringContent]::new($json,[Text.Encoding]::UTF8,'application/json')
    $http.PostAsync('/app',$content)
}
function Read-TestResponse($Task,[string]$Expected) {
    $res = $Task.GetAwaiter().GetResult()
    try {
        $r = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json -DateKind String
        if ($Expected) {
            $code = @{ invalid_request=400; busy=409; not_supported=501; not_found=404; timeout=504; forbidden=403; locked=423 }
            if ($r.ok -or $r.error.code -cne $Expected -or [int]$res.StatusCode -ne $code[$Expected]) {
                throw "Expected $Expected, received HTTP $([int]$res.StatusCode) $($r.error.code)."
            }
        } elseif (!$r.ok -or !$res.IsSuccessStatusCode) {
            throw "Unexpected HTTP $([int]$res.StatusCode) $($r.error.code) $($r.error.message)"
        }
        $r
    } finally { $res.Dispose() }
}
function Invoke-App($Body, [string]$Expected) {
    (Read-TestResponse (Send-AppAsync $Body) $Expected).data
}
function Get-TestData([string] $Path) {
    (Read-TestResponse ($http.GetAsync($Path)) '').data
}
function Get-MainTestWindow {
    $app = Invoke-App @{op='status';process_id=$fixture.Id}
    $w = @($app.windows | Where-Object title -like 'WinCon Stage2 *' | Where-Object title -ne 'WinCon Stage2 Secondary')
    Assert-Test ($w.Count -eq 1) 'Expected one primary fixture window.'
    $w[0]
}
function Wait-SecondaryWindow {
    # The shell can publish the desktop association after the form is already shown.
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $windows = (Invoke-App @{op='status';process_id=$fixture.Id}).windows
        $secondary = $windows | Where-Object title -eq 'WinCon Stage2 Secondary'
        if ($secondary.on_current_desktop -and $secondary.is_cloaked -eq $false) { return }
        Start-Sleep -Milliseconds 50
    } while ($deadline.ElapsedMilliseconds -lt 2000)
    throw 'The secondary window never joined the current desktop.'
}
function Test-Foreground([string] $WindowId) {
    $res = (Send-AppAsync @{op='focus';window_id=$WindowId}).GetAwaiter().GetResult()
    try {
        $r = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        $observed = (Invoke-Fixture state).foreground
        if ($observed) {
            Assert-Test ([int]$res.StatusCode -eq 200 -and $r.ok -and $r.data.focused) 'Unexpected focus error'
            Write-Output 'PASS focused=true, verified by fixture'
        } else {
            Assert-Test ([int]$res.StatusCode -eq 403 -and !$r.ok -and $r.error.code -eq 'forbidden' -and
                $r.data.focused -is [bool] -and !$r.data.focused -and !$r.error.retryable) 'Unexpected focus success or error'
            Write-Output 'PASS foreground refusal, focused=false, verified by fixture'
        }
    } finally { $res.Dispose() }
}
function Close-OwnedChild($Child) {
    if (!$Child) { return }
    try {
        if (!$Child.HasExited) { $Child.StandardInput.Close() }
        if (!$Child.WaitForExit(15000)) { throw "Child did not exit: $($Child.Id)" }
    } finally { $Child.Dispose() }
}

$fixture = $server = $headless = $null
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(20)
$scratch = $null
try {
    if ($Protected) {
        # Use an isolated copy so the normal development configuration is never edited.
        $work = Get-Item -LiteralPath "$root\Work-V2"
        if ($work.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked Work-V2' }
        $scratch = New-Item -ItemType Directory -Path (Join-Path $work.FullName ("protected-" + [guid]::NewGuid().ToString('N')))
        $isolated = Join-Path $scratch.FullName 'Bin-V2'
        [void][IO.Directory]::CreateDirectory("$isolated\Config")
        Copy-Item -LiteralPath "$stage\Bin" -Destination "$isolated\Bin" -Recurse
        Copy-Item -LiteralPath "$stage\Config\WinCon.example.json" -Destination "$isolated\Config"
        @{schema_version=1; app_wait_timeout_seconds=1; max_concurrent_requests=2
          additional_protected_process_paths=@($fixtureExe)} | ConvertTo-Json |
            Set-Content -LiteralPath "$isolated\Config\WinCon.V2.json" -Encoding utf8
        $stage = $isolated
    }
    $fixtureArgs = @()
    if ($IdentityChecks -or $DeviceCheck) { $fixtureArgs = @('--identity') }
    if ($DeviceCheck -eq 'HandleReuse') { $fixtureArgs = @('--window-reuse') }
    if ($DeviceCheck -eq 'ReleasePad') { $fixtureArgs = @('--release-pad') }
    if ($SessionCheck -or $DeviceCheck -in 'Display','Minimum','LayoutChange') { $fixtureArgs = @('--passive') }
    $fixture = Start-OwnedChild $fixtureExe $fixtureArgs
    $initial = Read-ReplyLine $fixture | ConvertFrom-Json
    $arguments = @('--stage2-local',"$($fixture.Id)")
    if (!$Protected -and !$SessionCheck -and !$DeviceCheck) {
        $headless = Start-OwnedChild $fixtureExe @('--headless')
        Assert-Test ((Read-ReplyLine $headless) -eq 'READY') 'Headless fixture did not start.'
        $arguments += "$($headless.Id)"
    }
    if ($Integrated) { $arguments = @('--stage9') }
    $server = Start-OwnedChild "$stage\Bin\WinCon.exe" $arguments
    Assert-Test ((Read-ReplyLine $server) -eq 'READY') 'Stage 2 did not start.'
    $listen = @(Get-NetTCPConnection -LocalPort 18767 -State Listen -OwningProcess $server.Id)
    Assert-Test ($listen.Count -eq 1) 'Unexpected test listener.'
    $http.BaseAddress = "http://$($listen[0].LocalAddress):18767/"
    $health = Get-TestData '/health'
    if ($Integrated) {
        Assert-Test ('ui' -in $health.capabilities -and 'input' -in $health.capabilities -and
            'system' -in $health.capabilities -and 'notice' -in $health.capabilities -and
            'archive_password_prompt' -in $health.capabilities -and $health.version -eq '2.1.0') 'Missing integrated endpoints'
    }
    $expectedState = $health.session_state -eq 'ready' -or ($SessionCheck -and $health.session_state -eq $SessionCheck)
    Assert-Test ($expectedState -and 'app' -in $health.capabilities -and 'requests' -in $health.capabilities) "Test desktop is $($health.session_state)"
    Write-Output "READY fixture=$($fixture.Id) server=$($server.Id) monitors=$($initial.screens.Count) dpi=$($initial.dpi)"
    if ($DeviceCheck) {
        if ($DeviceCheck -eq 'ReleasePad') {
            & "$PSScriptRoot\ReleasePad.ps1"
            return
        }
        & "$PSScriptRoot\AppDevice.ps1"
        return
    }
    if ($IdentityChecks) {
        . "$PSScriptRoot\AppIdentity.ps1"
        return
    }
    if ($SessionCheck) {
        & "$PSScriptRoot\AppSession.ps1"
        return
    }
    if ($InspectSeconds) { Start-Sleep -Seconds $InspectSeconds }
    $list = Invoke-App @{op='list';process_name='WINCONSTAGE2FIXTURE'}
    Assert-Test ($list.apps.Count -eq 1 -and $list.apps[0].process_id -eq $fixture.Id) 'Name matching'
    if ($Protected) {
        Assert-Test ($false -eq $list.apps[0].is_protected) 'Legacy path unexpectedly protected the fixture'
        $null = Invoke-App @{op='wait_exit';process_id=$fixture.Id;timeout_ms=1001} invalid_request
        $a = Send-AppAsync @{op='wait_exit';process_id=$fixture.Id}
        $b = Send-AppAsync @{op='wait_exit';process_id=$fixture.Id}
        Start-Sleep -Milliseconds 200
        $null = Invoke-App @{op='list'} busy
        $null = Get-TestData '/health'
        foreach ($task in @($a,$b)) {
            $expired = Read-TestResponse $task timeout
            Assert-Test ($expired.error.retryable -and $expired.data.elapsed_ms -ge 1000) 'Wait limit was not honored'
        }
        Write-Output 'PASS legacy paths ignored, 1s timeout, 2 slots and health exemption'
        return
    }
    $ambiguous = Invoke-App @{op='close';process_name='WINCONSTAGE2FIXTURE'} invalid_request
    Assert-Test ($ambiguous.candidates.Count -eq 2) 'Ambiguous process name'
    $noWindow = Invoke-App @{op='status';process_id=$headless.Id}
    Assert-Test ($noWindow.windows.Count -eq 0) 'Headless fixture has a window'
    $noTarget = @{process_id=$headless.Id;started_at=$noWindow.started_at}
    $null = Invoke-App (@{op='close'} + $noTarget) not_supported
    $null = Invoke-App (@{op='restore'} + $noTarget) not_found
    $null = Invoke-App (@{op='wait_ready';timeout_ms=0} + $noTarget) timeout
    $app = Invoke-App @{op='status';title='sTaGe2 FiXt'}
    Assert-Test ($app.process_id -eq $fixture.Id -and $app.started_at -match '\.\d{7}Z$' -and !$app.is_protected) 'Process identity or protection status'
    $target = @{process_id=$fixture.Id;started_at=$app.started_at}
    $w = Get-MainTestWindow
    Assert-Test ($w.is_visible -and $w.on_current_desktop -and $w.window_id) 'Visibility or virtual desktop query failed'
    if (!$WaitChecks) {
    Test-Foreground $w.window_id
    $null = Invoke-App @{op='focus';process_id=$fixture.Id} invalid_request
    $null = Invoke-App @{op='close';process_id=$fixture.Id;started_at='2001-01-01T00:00:00.0000000Z'} not_found
    $null = Invoke-App @{op='unknown'} invalid_request
    if ($Integrated) {
        # Use a read-only lookup. The stage 2 placeholders no longer exist on the integrated host.
        $null = Invoke-App @{op='status';window_id='missing-fixture'} not_found
        Write-Output 'PASS integrated missing window 404 (status only, no launch tested)'
    } else {
        $null = Invoke-App @{op='launch';target='missing-fixture'} not_supported
        $null = Invoke-App @{target='missing-fixture'} not_supported
        $null = Invoke-App @{op='launch_or_focus';kind='executable';target='missing-fixture'} not_supported
        Write-Output 'PASS stage 2 launch placeholders 501'
    }
    $null = Invoke-App @{op='list';client_request_id='not-allowed'} invalid_request
    $null = Invoke-App (@{op='wait_exit';timeout_ms=-1} + $target) invalid_request
    $null = Invoke-App (@{op='wait_ready';timeout_ms=0;client_request_id='not-allowed'} + $target) invalid_request
    $null = Invoke-App (@{op='wait_exit';timeout_ms=0} + $target) timeout
    $now = Invoke-App (@{op='wait_ready';timeout_ms=0} + $target)
    Assert-Test ($now.windows.Count -eq 1) 'Immediate readiness'
    Write-Output 'PASS list/status, exact process generation, invalid options and zero timeout'
    $null = Invoke-Fixture rename
    Assert-Test ((Get-MainTestWindow).window_id -ceq $w.window_id) 'Title change invalidated identity'
    $new = Invoke-Fixture recreate
    Start-Sleep -Milliseconds 200
    Assert-Test ((Get-MainTestWindow).window_id -cne $w.window_id) 'Recreated identity'
    $null = Invoke-App @{op='status';window_id=$w.window_id} not_found
    Write-Output "PASS recreated window, old HWND=$($initial.hwnd), new HWND=$($new.hwnd), previous window_id rejected"
    $null = Invoke-Fixture multi
    Wait-SecondaryWindow
    $many = Invoke-App (@{op='close'} + $target) invalid_request
    Assert-Test ($many.candidates.Count -eq 2) 'Ambiguous close'
    Assert-Test ((Invoke-App (@{op='wait_ready';timeout_ms=0} + $target)).windows.Count -eq 2) 'Multiple ready windows'
    $filtered = Invoke-App @{op='list';title='WinCon Stage2 sEcOndArY'}
    Assert-Test ($filtered.apps[0].windows.Count -eq 1 -and $filtered.apps[0].windows[0].title -like '*Secondary') 'Title filter'
    $null = Invoke-Fixture hide
    $null = Invoke-App @{op='wait_ready';title='WinCon Stage2 renamed';timeout_ms=200} timeout
    $null = Invoke-Fixture show
    $null = Invoke-Fixture single
    $null = Invoke-Fixture tool
    $null = Invoke-Fixture hide
    Wait-SecondaryWindow
    $none = Invoke-App (@{op='restore'} + $target) not_found
    Assert-Test ($none.candidates.Count -ge 1 -and $none.candidates[0].is_tool_window) 'Tool-only candidate'
    $tool = $none.candidates | Where-Object title -eq 'WinCon Stage2 Secondary' | Select-Object -First 1
    Assert-Test ($null -ne $tool) 'Missing fixture tool window'
    $null = Invoke-App @{op='resize_window';window_id=$tool.window_id;width=405;height=250}
    $null = Invoke-Fixture single
    $null = Invoke-App (@{op='wait_ready';timeout_ms=100} + $target) timeout
    $pending = Send-AppAsync (@{op='wait_ready';timeout_ms=3000} + $target)
    Start-Sleep -Milliseconds 150
    $null = Invoke-Fixture show
    Assert-Test ((Read-TestResponse $pending '').data.windows.Count -eq 1) 'Delayed readiness'
    Write-Output 'PASS rename, recreation, stale ID, ambiguity, tool-only, hidden and delayed ready'
    $w = Get-MainTestWindow
    Test-Foreground $w.window_id
    if ($VirtualDesktop) {
        $away = Invoke-Fixture away
        if ($away.desktopResult -eq 'moved') {
            try {
                Start-Sleep -Milliseconds 350
                $remote = Get-MainTestWindow
                Assert-Test ($remote.on_current_desktop -eq $false -and !$remote.is_visible) 'Another desktop incorrectly visible'
                $null = Invoke-App @{op='focus';window_id=$remote.window_id} forbidden
                $null = Invoke-App @{op='move_window';window_id=$remote.window_id;x=5;y=5} forbidden
                $null = Invoke-App (@{op='restore'} + $target) not_found
                $null = Invoke-App (@{op='wait_ready';timeout_ms=0} + $target) timeout
            } finally {
                Assert-Test ((Invoke-Fixture home).desktopResult -eq 'moved') 'Cannot restore fixture desktop'
            }
            Start-Sleep -Milliseconds 350
            $w = Get-MainTestWindow
            Assert-Test ($w.on_current_desktop -and $w.is_visible) 'Desktop was not restored'
            Write-Output 'PASS separate virtual desktop, rejection and restoration'
        } else { Write-Output "UNVERIFIED virtual desktop: $($away.desktopResult)" }
    }
    $null = Invoke-App (@{op='move_window';x=-200000;y=-200000} + $target) invalid_request
    $null = Invoke-App (@{op='resize_window';width=0;height=50} + $target) invalid_request
    $null = Invoke-App (@{op='minimize'} + $target)
    Assert-Test ((Get-MainTestWindow).is_minimized) 'Not minimized'
    $null = Invoke-App (@{op='move_window';x=0;y=0} + $target) invalid_request
    $null = Invoke-App (@{op='restore'} + $target)
    $null = Invoke-App (@{op='maximize'} + $target)
    Assert-Test ((Get-MainTestWindow).is_maximized) 'Not maximized'
    $null = Invoke-App (@{op='resize_window';width=500;height=320} + $target) invalid_request
    $null = Invoke-App (@{op='restore'} + $target)
    $tiny = Invoke-App (@{op='resize_window';width=1;height=1} + $target)
    $actual = Invoke-Fixture state
    Assert-Test ($tiny.bounds.width -eq $actual.width -and $tiny.bounds.height -eq $actual.height) 'Minimum size measurement'
    $null = Invoke-App (@{op='resize_window';width=480;height=260} + $target)
    $dpi = @()
    foreach ($s in $initial.screens) {
        $m = Invoke-App (@{op='move_window';x=$s.x+40;y=$s.y+50} + $target)
        $sz = Invoke-App (@{op='resize_window';width=480;height=260} + $target)
        $actual = Invoke-Fixture state
        Assert-Test ($actual.x -eq $m.bounds.x -and $actual.y -eq $m.bounds.y -and
            $actual.width -eq $sz.bounds.width -and $actual.height -eq $sz.bounds.height -and
            $actual.x -eq $s.x+40 -and $actual.y -eq $s.y+50) 'Physical window coordinates differ'
        $dpi += $actual.dpi
    }
    Write-Output "PASS minimize, maximize, restore, move and resize. Per-monitor DPI: $($dpi -join ',')"
    if (($dpi | Sort-Object -Unique | Measure-Object).Count -lt 2) { Write-Output 'UNVERIFIED mixed DPI' }
    if ($dpi.Count -lt 2) { Write-Output 'UNVERIFIED multiple displays' }
    $null = Invoke-Fixture pause
    $during = @{op='resize_window';window_id=$w.window_id;width=510;height=270;client_request_id=[guid]::NewGuid().ToString('N')}
    $active = Send-AppAsync $during
    Start-Sleep -Milliseconds 80
    Assert-Test ((Invoke-App $during).state -eq 'running') 'In-flight replay'
    if ($Integrated) {
        $null = Read-TestResponse ($http.GetAsync('/screen/monitors')) busy
        $null = Get-TestData '/health'
        Write-Output 'PASS screen busy during resize, health available'
    }
    $null = Invoke-App (@{op='minimize'} + $target) busy
    Assert-Test ((Read-TestResponse $active '').data.bounds.width -eq 510) 'Deferred resize'
    Write-Output 'PASS in-flight request replay and screen exclusion'
    $key = [guid]::NewGuid().ToString('N')
    $first = Invoke-App @{op='close';window_id=$w.window_id;client_request_id=$key}
    Assert-Test ($first.accepted -and !$first.exited) 'Close request acceptance'
    $again = Invoke-App ([ordered]@{client_request_id=$key;window_id=$w.window_id;op='close'})
    Assert-Test ($again.state -eq 'done' -and (Invoke-Fixture state).closeRequests -eq 1) 'Repeated close executed'
    $null = Invoke-App @{op='focus';window_id=$w.window_id;client_request_id=$key} invalid_request
    Assert-Test ((Get-TestData "/requests?client_request_id=$key").endpoint -eq '/app') 'Missing history'
    $id = [guid]::NewGuid().ToString('N')
    $invalid = @{op='resize_window';window_id='expired';width=450;height=260;client_request_id=$id}
    $null = Invoke-App $invalid not_found
    $failed = Invoke-App $invalid
    Assert-Test ($failed.state -eq 'failed' -and $failed.error_code -eq 'not_found') 'Failed record replay'
    Write-Output 'PASS normal close vetoed, replay, request fingerprint mismatch, failed replay'
    }
    $config = Get-Content "$stage\Config\WinCon.V2.json" -Raw | ConvertFrom-Json
    $limit = $config.max_concurrent_requests ?? 32
    if ($WaitChecks -and $limit -ne 32) { throw 'The 31 + 1 test needs the default 32 slots.' }
    if ($limit -gt 64 -or $limit -lt 2) { throw 'Load test requires 2..64 slots.' }
    $jobs = [Collections.Generic.List[object]]::new()
    $server.Refresh()
    $startCpu = $server.TotalProcessorTime
    $startMemory = $server.PrivateMemorySize64
    $startHandles = $server.HandleCount
    $timer = [Diagnostics.Stopwatch]::StartNew()
    for ($i=0; $i -lt $limit-1; $i++) { $jobs.Add((Send-AppAsync (@{op='wait_ready';timeout_ms=6000} + $noTarget))) }
    Start-Sleep -Milliseconds 1000
    $server.Refresh()
    $warmCpu = $server.TotalProcessorTime
    $warmTime = $timer.ElapsedMilliseconds
    Start-Sleep -Milliseconds 1500
    $server.Refresh()
    Write-Output ("wait_ready steady elapsed={0}ms CPU={1:F1}ms" -f ($timer.ElapsedMilliseconds-$warmTime),
        ($server.TotalProcessorTime-$warmCpu).TotalMilliseconds)
    $resized = Invoke-App (@{op='resize_window';width=480;height=260} + $target)
    $elapsed = $timer.ElapsedMilliseconds
    if ($WaitChecks -and ($jobs | Where-Object IsCompleted)) { throw 'A wait finished before the resize was verified.' }
    $server.Refresh()
    $cpuMs = ($server.TotalProcessorTime-$startCpu).TotalMilliseconds
    $delta = $server.PrivateMemorySize64-$startMemory
    $activeHandles = $server.HandleCount
    Write-Output ("wait_ready count={0} elapsed={1}ms CPU={2:F1}ms private_delta={3:F2}MiB" -f $jobs.Count,
        $elapsed,$cpuMs,($delta/1MB))
    $observed = Invoke-Fixture state
    Assert-Test ($resized.bounds.width -eq $observed.width -and $resized.bounds.height -eq $observed.height -and
        $observed.width -eq 480 -and $observed.height -eq 260) 'Resize while 31 requests were pending'
    $headless.StandardInput.Close()
    foreach ($job in $jobs) { $null = Read-TestResponse $job not_found }
    if ($WaitChecks) {
        Start-Sleep -Milliseconds 500
        $server.Refresh()
        $waitRecord = [ordered]@{
            host=$server.Id; requests=$jobs.Count; elapsed_ms=$elapsed; cpu_ms=$cpuMs; private_delta=$delta
            private_start=$startMemory; private_after=$server.PrivateMemorySize64; handles_start=$startHandles
            handles_active=$activeHandles; handles_after=$server.HandleCount; width=$observed.width; height=$observed.height
            host_mode=$arguments[0]; dll_sha256=(Get-FileHash -LiteralPath "$stage\Bin\WinCon.dll").Hash
        }
    }
    Write-Output 'PASS headless close unsupported, wait_ready did not occupy screen or follow an exited process'
    $jobs.Clear()
    for ($i=0; $i -lt $limit-1; $i++) { $jobs.Add((Send-AppAsync (@{op='wait_exit';timeout_ms=6000} + $target))) }
    Start-Sleep -Milliseconds 350
    $null = Invoke-App (@{op='resize_window';width=470;height=260} + $target)
    $short = Send-AppAsync (@{op='wait_exit';timeout_ms=1500} + $target)
    Start-Sleep -Milliseconds 300
    $overflow = Read-TestResponse (Send-AppAsync @{op='list'}) busy
    if ($Integrated) {
        $screenBusy = Read-TestResponse ($http.GetAsync('/screen/monitors')) busy
        Write-Output 'PASS shared 32-slot limit on screen queries'
    }
    $during = Get-TestData '/health'
    $shortResult = Read-TestResponse $short timeout
    $available = Invoke-App @{op='list';process_name='WINCONSTAGE2FIXTURE'}
    Assert-Test ($available.apps.Count -eq 1 -and $available.apps[0].process_id -eq $fixture.Id) 'Slot was not released'
    $null = Invoke-Fixture allow
    $finalClose = @{op='close';window_id=$w.window_id;client_request_id=[guid]::NewGuid().ToString('N')}
    Assert-Test ((Invoke-App $finalClose).accepted) 'Final close was not accepted'
    foreach ($job in $jobs) { Assert-Test ((Read-TestResponse $job '').data.exited) 'Wait did not see process exit' }
    $null = Invoke-App (@{op='wait_exit';timeout_ms=0} + $target) not_found
    Assert-Test ((Invoke-App $finalClose).state -eq 'done') 'Replay after process exit'
    if ($WaitChecks) {
        $waitRecord.full_requests = $jobs.Count+1
        $waitRecord.app_error = $overflow.error.code
        $waitRecord.screen_error = $screenBusy.error.code
        $waitRecord.health_version = $during.version
        $waitRecord.short_error = $shortResult.error.code
        $waitRecord.exits = $jobs.Count
    }
    Write-Output "PASS $limit parallel waits, screen not occupied, busy overflow, health exemption and verified exit"
} finally {
    $http.Dispose()
    try { Close-OwnedChild $server } finally {
        try { Close-OwnedChild $fixture } finally { Close-OwnedChild $headless }
    }
    if ($scratch) {
        $path = (Resolve-Path -LiteralPath $scratch.FullName).ProviderPath
        if ((Split-Path -Parent $path) -ne $work.FullName -or (Split-Path -Leaf $path) -notmatch '^protected-[0-9a-f]{32}$' -or
            (Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected scratch path' }
        Remove-Item -LiteralPath $path -Recurse -Force
    }
    Assert-Test (!([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 18767)) 'Test listener survived'
}
Write-Output 'PASS owned processes exited and 18767 released'
if ($WaitChecks) {
    # Only emit the series after both phases and the owned-process cleanup succeeded.
    $save = [IO.Directory]::CreateDirectory("$root\Work-V2\Measurements").FullName
    $csv = Join-Path $save ('waits-' + [guid]::NewGuid().ToString('N') + '.csv')
    [pscustomobject]$waitRecord | Export-Csv -LiteralPath $csv -NoClobber
    Write-Output $csv
}
