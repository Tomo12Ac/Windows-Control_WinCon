#Requires -Version 7.5
# Offline regression tests for both timing readers. No listener or saved run needed.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stamp = [guid]::NewGuid().ToString('N')
$dir = Join-Path $root "Work-V2/measurement-test-$stamp"
$csv = Join-Path $dir "http-v2-$stamp.csv"
$load = Join-Path $dir "http-load-v2-$stamp.csv"
$waitCsv = Join-Path $dir "waits-$stamp.csv"
$json = Join-Path $dir "v2-Http-$stamp.json"
$run = [ordered]@{
    completed=$true; mode='Http'; port=18767; pid=123; http=[IO.Path]::GetFileName($csv)
    started_utc='2026-01-01T00:00:00Z'; observation_end_utc='2026-01-01T00:00:02Z'
    exited_utc='2026-01-01T00:00:03Z'
}
$names = 'health','info','list','read','download'
$rows = foreach ($name in $names) {
    foreach ($i in 0..30) {
        [pscustomobject]@{name=$name; sample=$i; utc='2026-01-01T00:00:01Z'; ms='2'
            request_bytes=0; response_bytes=100; status='200'; error=''}
    }
}
$points = foreach ($name in $names) {
    foreach ($point in 'start','middle','end') {
        [pscustomobject]@{name=$name; point=$point; pid=123; cpu_ms=1; private_bytes=1024
            working_set_bytes=2048; handles=10; threads=2}
    }
}
$null = New-Item -ItemType Directory -Path $dir
try {
    $points | Export-Csv -LiteralPath $load
    $run | ConvertTo-Json | Set-Content -LiteralPath $json
    foreach ($value in '','0','-1','NaN','500') {
        $rows[0].ms = $value
        $rows | Export-Csv -LiteralPath $csv
        $series = @(& "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $csv)
        if ($series.Count -ne 5) { throw 'Expected five timing groups.' }
        $checks = @($series[0])
        try {
            $summary = & "$PSScriptRoot/Test-Stage9Measurements.ps1" -RunFile $json
            if ($value -eq 'NaN') { throw 'Non-finite time accepted.' }
            $checks += $summary.http['health']
        } catch {
            if ($value -ne 'NaN' -or $_.Exception.Message -cne 'Missing, reordered or invalid HTTP sample health/0.') { throw }
        }
        foreach ($result in $checks) {
            if ($result.warmup_failed -isnot [bool] -or $result.warmup_failed -ne ($value -ne '500') -or
                $result.ok -ne 30 -or $result.failed -ne 0 -or $result.mean_ms -ne 2 -or $result.max_ms -ne 2) {
                throw "Incorrect warmup or measured samples for '$value'."
            }
        }
    }
    foreach ($value in 'NaN','Infinity','','-1','0.5','1.5') {
        # The start and end totals are both 1. A different middle is a regression on one side.
        $points[1].cpu_ms = $value
        $points | Export-Csv -LiteralPath $load
        try {
            $null = & "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $csv
            throw "Invalid CPU sample accepted: '$value'."
        } catch {
            if ($_.Exception.Message -cne 'Invalid CPU sample: health') { throw }
        }
    }
    $points[1].cpu_ms = 1
    foreach ($field in 'private_bytes','working_set_bytes','handles','threads') {
        $saved = $points[1].$field
        foreach ($invalid in '-1','0','','1.5') {
            $points[1].$field = $invalid
            $points | Export-Csv -LiteralPath $load
            try {
                $null = & "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $csv
                throw "Invalid resource sample accepted: $field"
            } catch {
                if ($_.Exception.Message -cne "Invalid resource sample: health/$field") { throw }
            }
        }
        $points[1].$field = $saved
    }
    $waitRow = [pscustomobject]@{
        host=123; requests=31; width=480; height=260; elapsed_ms=2000; cpu_ms=30
        private_start=1024; private_delta=-1; private_after=2048
        handles_start=10; handles_active=12; handles_after=11
    }
    $waitRow | Export-Csv -LiteralPath $waitCsv
    $waiting = & "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $waitCsv
    if ($waiting.private_delta -ne -1) { throw 'Active and post-wait memory readings were conflated.' }
    $waitRow.private_delta = -1024
    $waitRow | Export-Csv -LiteralPath $waitCsv
    try {
        $null = & "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $waitCsv
        throw 'Zero active memory accepted.'
    } catch {
        if ($_.Exception.Message -notlike 'Impossible memory during wait:*') { throw }
    }
    foreach ($p in $points) { $p.pid = 0 }
    $points | Export-Csv -LiteralPath $load
    try {
        $null = & "$PSScriptRoot/Test-TimingSeries.ps1" -Csv $csv
        throw 'Zero HTTP load PID accepted.'
    } catch {
        if ($_.Exception.Message -notlike 'Incomplete load data or mixed host processes:*') { throw }
    }
    foreach ($value in 0,-1,$null,$true,'123',1.5) {
        $run.pid = $value
        $run | ConvertTo-Json | Set-Content -LiteralPath $json
        try {
            $null = & "$PSScriptRoot/Test-Stage9Measurements.ps1" -RunFile $json
            throw "Invalid PID accepted: '$value'."
        } catch {
            if ($_.Exception.Message -cne 'Invalid measurement process ID.') { throw }
        }
    }
    $run.pid = 123
    foreach ($value in 'true','false',1,$false,$null,'missing') {
        $run.completed = $value
        if ($value -is [string] -and $value -eq 'missing') { $run.Remove('completed') }
        $run | ConvertTo-Json | Set-Content -LiteralPath $json
        try {
            $null = & "$PSScriptRoot/Test-Stage9Measurements.ps1" -RunFile $json
            throw "Invalid completion marker accepted: '$value'."
        } catch {
            if ($_.Exception.Message -cne 'Run incomplete, wrong port, or unknown mode.') { throw }
        }
    }
    $run.completed = $true
    $run.mode = 'Startup'
    $run.Remove('http')
    $run.ready_ms = 400.5
    $run.health_start_ms = 400.5
    $run.health_end_ms = 520
    $run.info_start_ms = 520
    $run.info_end_ms = 2000
    $run | ConvertTo-Json | Set-Content -LiteralPath $json
    $startup = & "$PSScriptRoot/Test-Stage9Measurements.ps1" -RunFile $json
    if ($startup.health_ms -ne 119.5 -or $startup.info_ms -ne 1480) { throw 'Incorrect startup intervals.' }
    foreach ($case in @(
        @{ready_ms=$false}, @{ready_ms='0'}, @{ready_ms=$null}, @{ready_ms=0},
        @{health_start_ms=399}, @{health_end_ms=400.5}, @{info_start_ms=519},
        @{info_end_ms=520}, @{info_end_ms=2000.1}, @{info_end_ms=50000}
    )) {
        $bad = [ordered]@{} + $run
        $field = @($case.Keys)[0]
        $bad[$field] = $case[$field]
        $bad | ConvertTo-Json | Set-Content -LiteralPath $json
        try {
            $null = & "$PSScriptRoot/Test-Stage9Measurements.ps1" -RunFile $json
            throw "Invalid startup field accepted: $field"
        } catch {
            if ($_.Exception.Message -cne "Invalid startup time: $field.") { throw }
        }
    }
} finally {
    foreach ($path in $csv,$load,$waitCsv,$json) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($dir, $false)
}
'PASS: 5 warmups per reader, 6 completion, 11 startup, 6 CPU, 7 PID, 16 resource and 2 wait cases.'
