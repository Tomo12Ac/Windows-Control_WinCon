#Requires -Version 7.4
# Requires an already running V1 and an approved Tailscale ACL/firewall for TCP 18767.
# Only the two processes created by this script receive a local shutdown signal.
[CmdletBinding()]
param([ValidateRange(0,3600)][int] $HoldSeconds = 0)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = Join-Path $root 'Bin-V2'
$exe = Join-Path $stage 'Bin\WinCon.exe'
$port = 18767
$v1 = @(Get-Process -Name WinCon | Where-Object Path -eq "$root\Bin\WinCon.exe")
if ($v1.Count -ne 1 -or $v1[0].SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) {
    throw 'Expected one V1 in this session.'
}
$production = $v1[0]
$listener = @(Get-NetTCPConnection -LocalPort 18765 -State Listen -OwningProcess $production.Id)
if ($listener.Count -ne 1 -or $listener[0].LocalAddress -notmatch '^100\.(6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])\.') {
    throw 'Unexpected V1 binding.'
}
$base = "http://$($listener[0].LocalAddress):$port"
function Assert-FreeTestPort {
    if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $port) {
        throw 'Port 18767 is not free.'
    }
}
function Get-ProductionSnapshot {
    if ($production.HasExited) { throw 'Original V1 is no longer running.' }
    $files = Get-ChildItem -LiteralPath "$root\Bin","$root\Config" -File -Recurse -Force | Sort-Object FullName
    $hashes = foreach ($file in $files) {
        $file.FullName + '=' + (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    ($hashes -join "`n") + (Export-ScheduledTask -TaskName 'MuseControl.WinCon.V1')
}
function Start-StageHost([string] $HomePath) {
    $start = [Diagnostics.ProcessStartInfo]::new("$HomePath\Bin\WinCon.exe")
    $start.WorkingDirectory = $HomePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.ArgumentList.Add('--stage1')
    $tempDir = [IO.Directory]::CreateDirectory("$HomePath\Work\Temp").FullName
    $start.Environment['TEMP'] = $tempDir
    $start.Environment['TMP'] = $tempDir
    [Diagnostics.Process]::Start($start)
}
function Close-StageHost([Diagnostics.Process] $Child) {
    try {
        if (-not $Child.HasExited) { $Child.StandardInput.Close() }
        if (-not $Child.WaitForExit(15000)) { throw 'Child did not exit after closing its input.' }
    } finally {
        $Child.Dispose()
    }
}
function Assert-RejectedStartup([string] $HomePath, [int] $ExpectedCode) {
    $child = Start-StageHost $HomePath
    try {
        if (-not $child.WaitForExit(10000) -or $child.ExitCode -ne $ExpectedCode -or
            $child.StandardOutput.ReadToEnd().Contains('READY')) {
            throw "Expected startup rejection $ExpectedCode."
        }
    } finally { Close-StageHost $child }
}
function Test-Health {
    $health = Invoke-RestMethod -NoProxy -MaximumRedirection 0 -Uri "$base/health" -TimeoutSec 5
    if (-not $health.ok -or $health.data.version -ne '2.0.0' -or $health.data.api_version -ne 1 -or
        $health.data.platform -ne 'windows' -or $health.data.capabilities.Count -ne 1 -or
        $health.data.capabilities[0] -ne 'health') { throw 'Stage 1 health contract mismatch.' }
}

Assert-FreeTestPort
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Build the stage 1 host first.' }
foreach ($path in @($stage,"$stage\Bin","$stage\Config","$stage\Work","$stage\Logs","$stage\Data","$root\Work-V2")) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Linked test directory.'
    }
}
$snapshot = Get-ProductionSnapshot
# Use a fresh copy for negative tests. Never replace an existing development configuration.
$testId = [guid]::NewGuid().ToString('N')
$testRoot = (New-Item -ItemType Directory -Path "$root\Work-V2\startup-$testId").FullName
$probe = Join-Path $testRoot 'Bin-V2'
try {
    $null = New-Item -ItemType Directory -Path "$probe\Config"
    Copy-Item -LiteralPath "$stage\Bin" -Destination "$probe\Bin" -Recurse
    Copy-Item -LiteralPath "$stage\Config\WinCon.example.json" -Destination "$probe\Config"
    $sidecar = "$probe\Config\WinCon.V2.json"
    $invalid = @(
        '{', '{}', 'null', '{"schema_version":1,"unrecognized":"test-only-secret"}',
        '{"schema_version":1,"schema_version":1}', '{"schema_version":1,"port":18765}',
        '{"schema_version":"1"}', '{"schema_version":0}', '{"schema_version":2}'
    )
    foreach ($case in $invalid) {
        [IO.File]::WriteAllText($sidecar,$case)
        Assert-RejectedStartup $probe 4
        if ([IO.File]::ReadAllText($sidecar) -cne $case) { throw 'Invalid settings were changed.' }
    }
    $primary = "$probe\Config\WinCon.json"
    $conflict = Get-Content -LiteralPath $primary -Raw | ConvertFrom-Json
    $conflict.port = 18765
    [IO.File]::WriteAllText($primary,($conflict | ConvertTo-Json))
    [IO.File]::WriteAllText($sidecar,'{"schema_version":1}')
    Assert-RejectedStartup $probe 4
    $events = @(Get-ChildItem -LiteralPath "$probe\Logs" -Filter '*.jsonl' | Get-Content | ConvertFrom-Json)
    if ($events.Count -ne $invalid.Count + 1 -or @($events | Where-Object {
        $_.endpoint -ne 'startup' -or $_.ok -or $_.error_code -ne 'internal' -or -not $_.reason -or
        $_.reason -match 'test-only-secret|unrecognized'
    }).Count) { throw 'Rejected startup logs missing or contained configuration values.' }
    Assert-FreeTestPort
    Write-Output "PASS $($events.Count) invalid startup cases, no listener, no rewriting, sanitized reasons."

    foreach ($iteration in 1,2) {
        $child = Start-StageHost $stage
        try {
            $line = $child.StandardOutput.ReadLineAsync()
            if (-not $line.Wait(20000) -or $line.Result -ne 'READY') { throw 'No readiness signal.' }
            if ($production.HasExited -or $child.SessionId -ne $production.SessionId) { throw 'Session mismatch.' }
            $bound = @(Get-NetTCPConnection -LocalPort $port -State Listen)
            if ($bound.Count -ne 1 -or $bound[0].OwningProcess -ne $child.Id -or
                $bound[0].LocalAddress -ne $listener[0].LocalAddress) { throw 'Listener ownership mismatch.' }
            Test-Health
            $common = Get-Content -LiteralPath "$stage\Config\WinCon.json" -Raw | ConvertFrom-Json
            $v2 = Get-Content -LiteralPath "$stage\Config\WinCon.V2.json" -Raw | ConvertFrom-Json
            if ($v2.schema_version -ne 1 -or $common.port -ne $port -or
                (Get-ChildItem -LiteralPath "$stage\Config" -Force -Filter '*.tmp')) { throw 'Configuration mismatch.' }
            foreach ($path in 'Work\Temp','Data\CommandOutput','Logs') {
                if (-not (Test-Path -LiteralPath "$stage\$path" -PathType Container)) { throw "Missing $path" }
            }
            if ($iteration -eq 1) {
                Assert-RejectedStartup $stage 3
                Test-Health
                $blocked = Invoke-RestMethod -Uri "$base/health" -Headers @{ Origin = 'https://probe.invalid' } `
                    -NoProxy -MaximumRedirection 0 -SkipHttpErrorCheck -StatusCodeVariable httpStatus
                if ($httpStatus -ne 403 -or $blocked.error.code -ne 'forbidden') { throw 'Origin guard failed.' }
                Write-Output 'PASS duplicate instance rejected, original still healthy, Origin rejected.'
            }
            Write-Output "PASS start $iteration V1 PID $($production.Id), V2 PID $($child.Id), session $($child.SessionId), 18767 /health."
            if ($iteration -eq 2 -and $HoldSeconds -gt 0) {
                Write-Output "Holding the second instance for up to $HoldSeconds seconds."
                $end = [DateTime]::UtcNow.AddSeconds($HoldSeconds)
                while ([DateTime]::UtcNow -lt $end) {
                    if ($production.HasExited -or $child.HasExited) { throw 'A monitored process exited.' }
                    if (Test-Path -LiteralPath "$probe\finish-check") { break }
                    Start-Sleep -Seconds 1
                }
            }
        } finally { Close-StageHost $child }
        Assert-FreeTestPort
    }
    $v1Bound = @(Get-NetTCPConnection -LocalPort 18765 -State Listen -OwningProcess $production.Id)
    if ($v1Bound.Count -ne 1 -or $v1Bound[0].LocalAddress -ne $listener[0].LocalAddress -or
        (Get-ProductionSnapshot) -cne $snapshot) { throw 'V1 state changed.' }
    Write-Output 'PASS V2 stopped, V1 PID, listener, Bin, Config and task definition unchanged.'
} finally {
    $actual = (Resolve-Path -LiteralPath $testRoot).ProviderPath
    if ($actual -ne "$root\Work-V2\startup-$testId" -or
        ((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $actual -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Unexpected startup fixture, left in place: $actual"
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
    if (Test-Path -LiteralPath $actual) { throw 'Startup fixture cleanup incomplete.' }
}
