# The only target is the unique, local, synthetic host copy created by Test-Files.ps1.
if ($Suite -ne 'Lifecycle' -or $base -ne "$stage\Work\Stage7Fixture" -or
    $stage -ne "$runRoot\Bin-V2" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite Lifecycle.'
}
$exe = "$stage\Bin\WinCon.exe"
$uri = [uri]$origin
function Get-OwnedFixture {
    @(Get-Process -Name WinCon -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)
}
function Confirm-Owner([Diagnostics.Process]$Target) {
    if (!$Target -or $Target.HasExited -or $Target.Path -ne $exe -or $uri.Port -ne 18767) { throw 'Not the test host.' }
    $owner = @(Get-NetTCPConnection -LocalPort 18767 -State Listen -OwningProcess $Target.Id)
    if ($owner.Count -ne 1 -or $owner[0].LocalAddress -ne $uri.Host) { throw 'Not the test listener.' }
}
function Wait-NewHost([string]$Id,[int]$Old) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    do {
        $next = @(Get-OwnedFixture | Where-Object Id -ne $Old)
        if ($next.Count -eq 1 -and (Get-FileListener)) {
            Confirm-Owner $next[0]
            $health = (Get-FileReply '/health').data
            if ($health.last_restart.restart_id -ne $Id -or !$health.last_restart.finished_at -or
                'system' -notin $health.capabilities -or $health.version -ne '2.0.0') { throw 'Restart identity mismatch.' }
            return $next[0]
        }
        Start-Sleep -Milliseconds 100
    } while ($time.Elapsed.TotalSeconds -lt 25)
    throw 'Successor did not become ready.'
}
function Start-ObservedCompression([string]$Label) {
    $archive = "$base\$Label.7z"
    $id = Start-FileJob @{op='compress';path=$samplePath;destination=$archive;format='7z';method='lzma2';
        level=7;threads=1;dictionary_bytes=1MB}
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($current.Id) AND Name='7z.exe'" -Property ProcessId)
        if ($children.Count -eq 1) {
            $worker = Get-Process -Id $children[0].ProcessId
            $null = $worker.Handle
            if (!$worker.HasExited) { return @{id=$id;process=$worker;archive=$archive} }
        }
        Start-Sleep -Milliseconds 15
    } while ($timer.Elapsed.TotalSeconds -lt 5)
    throw 'Could not observe the owned worker.'
}
$samplePath = "$base\original.bin"
$sampleData = [byte[]]::new(12MB)
[Random]::new(961).NextBytes($sampleData)
[IO.File]::WriteAllBytes($samplePath,$sampleData)
$current = $server
$pending = $null
try {
    Confirm-Owner $current
    $null = Invoke-FileCheck @{op='invalid'} 400 '/system'
    $null = Invoke-FileCheck @{op='write';path="$base\receipt.txt";text='test';client_request_id='used-by-file'}
    $null = Invoke-FileCheck @{op='stop';client_request_id='used-by-file'} 400 '/system'
    $prior = (Get-FileReply '/requests?client_request_id=used-by-file').data
    if ($prior.endpoint -ne '/file' -or $prior.state -ne 'done') { throw 'Cross-endpoint conflict lost the file record.' }
    Write-Output 'PASS conflicting endpoint rejected, original record retained'

    # Simulate only the failure of this disposable host's own compression worker.
    # Pin the process handle and verify its parent and unique work directory first.
    $temp = "$stage\Work\Temp"
    $workerJob = Start-ObservedCompression 'worker-crash'
    $worker = $workerJob.process
    try {
        $owned = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($current.Id) AND ProcessId=$($worker.Id) AND Name='7z.exe'" -Property CommandLine)
        $working = @([IO.Directory]::GetDirectories($temp,'archive-*'))
        if ($current.HasExited -or $worker.HasExited -or $owned.Count -ne 1 -or $working.Count -ne 1 -or
            $owned[0].CommandLine -cnotmatch ([regex]::Escape("$($working[0])\") + '[0-9a-f]{32}\.7z') -or
            (Get-FileReply "/job/$($workerJob.id)").data.state -ne 'running') {
            throw 'Could not establish ownership of the compression worker.'
        }
        $worker.Kill()
        if (!$worker.WaitForExit(3000) -or !$worker.ExitCode) { throw 'Expected an interrupted worker.' }
    } finally { $worker.Dispose() }
    $failedJob = Wait-FileJob $workerJob.id failed
    if ($failedJob.error.code -ne 'internal' -or $failedJob.result -or $current.HasExited -or
        (Test-Path -LiteralPath $workerJob.archive) -or (Test-Path -LiteralPath $working[0])) {
        throw 'Failed worker left an archive, working directory or incorrect result.'
    }
    Assert-FileContent $samplePath $sampleData
    Write-Output 'PASS interrupted 7-Zip worker, failed job, no archive or scratch, original and host intact'

    foreach ($action in 'restart','restart_force','stop','crash') {
        if ($action -eq 'crash') { Start-FileHost; $current = $server }
        Confirm-Owner $current
        $oldId = $current.Id
        $null = $current.Handle
        if ($action -in 'restart','restart_force') {
            # Keep one ordinary HTTP transfer in flight while the lifecycle request is accepted.
            $path = "$base\$action.bin"
            $pending = [Net.Sockets.TcpClient]::new()
            $pending.Connect([ipaddress]::Parse($uri.Host),18767)
            $headers = ("POST /file/upload?path=$([uri]::EscapeDataString($path)) HTTP/1.1",
                "Host: $($uri.Authority)",'Content-Type: application/octet-stream','Content-Length: 2','','x') -join [Environment]::NewLine
            $pending.GetStream().Write([Text.Encoding]::ASCII.GetBytes($headers))
            $waiting = [Diagnostics.Stopwatch]::StartNew()
            while (![IO.Directory]::GetFiles($base,'.wincon-*.tmp').Length) {
                if ($waiting.Elapsed.TotalSeconds -gt 4) { throw 'Upload did not start.' }
                Start-Sleep -Milliseconds 20
            }
        }
        $active = Start-ObservedCompression $action
        if ($active.process.HasExited) { throw 'Worker was not active.' }
        if ($action -eq 'crash') {
            # Kill the disposable test host only. Its own job must clean up the worker.
            $writing = [Diagnostics.Stopwatch]::StartNew()
            while (![IO.Directory]::GetFiles($temp,'*.7z',[IO.SearchOption]::AllDirectories).Length) {
                if ($active.process.HasExited -or $writing.Elapsed.TotalSeconds -gt 4) { throw 'Missing active compression output.' }
                Start-Sleep -Milliseconds 10
            }
            Start-Sleep -Milliseconds 120
            if ($active.process.HasExited) { throw 'Compression ended before the crash test.' }
            if ($current.Path -ne $exe -or $current.Id -ne $server.Id) { throw 'Wrong fixture.' }
            $current.Kill()
        } else {
            $answer = (Invoke-FileCheck @{op=$action;client_request_id="probe-$action"} 200 '/system').data
            if (!$answer.accepted -or (($action -ne 'stop') -ne [bool]$answer.restart_id)) { throw "Invalid $action reply." }
            if ($action -eq 'restart') {
                $null = Get-FileReply '/health' 409
                $receipt = (Invoke-FileCheck @{op=$action;client_request_id="probe-$action"} 200 '/system').data
                if ($receipt.state -ne 'done') { throw 'Restart request was not deduplicated.' }
                $prior = (Invoke-FileCheck @{op='stop';client_request_id="probe-$action"} 200 '/system').data
                if ($prior.endpoint -ne '/system' -or $prior.state -ne 'done') { throw 'V1 lifecycle replay lost.' }
                $pending.GetStream().WriteByte(121)
            }
        }
        $waitMs = if ($action -eq 'restart_force') { 9000 } else { 20000 }
        if (!$current.WaitForExit($waitMs) -or ($action -ne 'crash' -and $current.ExitCode -ne 0)) { throw 'Shutdown failed.' }
        if ($pending) {
            $pending.Dispose()
            $pending = $null
            if ($action -eq 'restart') { Assert-FileContent $path ([byte[]](120,121)) }
            elseif (Test-Path -LiteralPath $path) { throw 'Forced restart published a partial transfer.' }
            if ([IO.Directory]::GetFiles($base,'.wincon-*.tmp').Length) { throw 'Upload staging file not removed.' }
        }
        if (!$active.process.WaitForExit(3000)) { throw '7-Zip survived.' }
        $active.process.Dispose()
        $current.Dispose()
        $server = $current = $null
        if (Test-Path -LiteralPath $active.archive) { throw 'Interrupted archive was published.' }
        Assert-FileContent $samplePath $sampleData
        $scratch = @([IO.Directory]::GetDirectories($temp,'archive-*'))
        if ($action -eq 'crash') {
            # The parent has no opportunity to run finally. Inspect the isolated
            # scratch before starting the replacement host.
            $residue = @(foreach ($dir in $scratch) { Get-ChildItem -LiteralPath $dir -File -Force })
            $total = [long]($residue | Measure-Object Length -Sum).Sum
            Write-Output "Observed after host crash: $($scratch.Count) scratch directories, $($residue.Count) files, $total bytes"
        } elseif ($scratch.Count) { throw "Archive scratch survived $action" }
        if ($action -in 'restart','restart_force') {
            $current = Wait-NewHost $answer.restart_id $oldId
            $null = Get-FileReply "/job/$($active.id)" 404
            $null = Get-FileReply "/requests?client_request_id=probe-$action" 404
            Write-Output "PASS $action PID $oldId -> $($current.Id), restart ID, no old job/receipt or orphaned 7-Zip"
        } else {
            if ((Get-OwnedFixture) -or (Get-FileListener)) { throw 'Unexpected process or port.' }
            Write-Output "PASS $action PID $oldId and its 7-Zip exited, original retained"
        }
    }
    . "$PSScriptRoot\CompressionRecovery.ps1"
} finally {
    if ($pending) { $pending.Dispose() }
    # Only the initial copied process has a standard-input controller. A successor is detached.
    foreach ($remaining in @(Get-OwnedFixture)) {
        if (!$remaining.HasExited -and $remaining.Path -eq $exe) {
            $remaining.Kill()
            if (!$remaining.WaitForExit(10000)) { throw 'Test host cleanup failed.' }
        }
    }
    if ($server) { $server.Dispose(); $server = $null }
}
