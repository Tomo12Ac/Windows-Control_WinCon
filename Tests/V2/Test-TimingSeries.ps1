#Requires -Version 7.5
# Recheck stage 9.5 CSVs offline. Sample 0 warms the host and never enters the timing distribution.
[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Csv)
$ErrorActionPreference = 'Stop'
foreach ($file in $Csv) {
    $item = Get-Item -LiteralPath $file
    if ($item.BaseName -notmatch '^(comparisons|process-v2|files-v2|transfer-v2|http-v2|waits)-([0-9a-f]{32})$') {
        throw "Unknown measurement series: $file"
    }
    $kind = $Matches[1]
    $stamp = $Matches[2]
    if ($kind -eq 'waits') {
        $series = @(Import-Csv -LiteralPath $item.FullName)
        $w = $series[0]
        if ($series.Count -ne 1 -or [int]$w.host -lt 1 -or [int]$w.requests -ne 31 -or
            [int]$w.width -ne 480 -or [int]$w.height -ne 260 -or ![double]::IsFinite([double]$w.elapsed_ms) -or
            [double]$w.elapsed_ms -le 0 -or $w.private_delta -notmatch '^-?[0-9]+$' -or
            !$w.cpu_ms -or ![double]::IsFinite([double]$w.cpu_ms) -or [double]$w.cpu_ms -lt 0 -or
            [long]$w.private_start -le 0 -or [long]$w.private_after -le 0 -or
            [int]$w.handles_start -le 0 -or [int]$w.handles_active -le 0 -or [int]$w.handles_after -le 0) {
            throw "Invalid waiting measurements: $file"
        }
        # The delta is sampled while requests are pending. private_after
        # is read later, after they have finished, and need not match.
        $activeBytes = [decimal][long]$w.private_start + [long]$w.private_delta
        if ($activeBytes -le 0 -or $activeBytes -gt [long]::MaxValue) {
            throw "Impossible memory during wait: $file"
        }
        $complete = 'host_mode' -in $w.PSObject.Properties.Name
        if ($complete -and ($w.host_mode -cne '--stage9' -or $w.dll_sha256 -notmatch '^[0-9a-f]{64}$' -or
            [int]$w.full_requests -ne 32 -or $w.app_error -cne 'busy' -or $w.screen_error -cne 'busy' -or
            $w.health_version -cne '2.1.0' -or $w.short_error -cne 'timeout' -or [int]$w.exits -ne 31)) {
            throw "Incomplete waiting or recovery checks: $file"
        }
        [pscustomobject]@{name='waits'; requests=[int]$w.requests; elapsed_ms=[double]$w.elapsed_ms
            cpu_ms=[double]$w.cpu_ms; handles=[int[]]@($w.handles_start,$w.handles_active,$w.handles_after)
            private_delta=[long]$w.private_delta; integrated_32_verified=$complete; dll_sha256=$w.dll_sha256}
        continue
    }
    $expected = switch ($kind) {
        comparisons {
            'all-100','first-10','pages-10x10','first-10-reconnect','read-3-serial','read-3-parallel',
            'ui-default','ui-matches','png-original','png-crop','png-half','jpeg-half','individual-and-image','sequence-and-image'
        }
        process-v2 {
            'app-list','app-status','pid-memory','pair-memory','pid-cpu','pair-cpu','pid-gpu','pair-gpu','pid-all','pair-all'
        }
        transfer-v2 { 'upload','upload-id','upload-replay' }
        files-v2 { 'upload','download','compress','extract' }
        http-v2 { 'health','info','list','read','download' }
    }
    $rows = @(Import-Csv -LiteralPath $item.FullName)
    if ($rows.Count -ne $expected.Count * 31) { throw "Incomplete or extra rows: $file" }
    $load = $null
    if ($kind -in 'comparisons','http-v2') {
        $prefix = if ($kind -eq 'comparisons') { 'comparisons-load' } else { 'http-load-v2' }
        $load = @(Import-Csv -LiteralPath (Join-Path $item.DirectoryName "$prefix-$stamp.csv"))
        if ($load.Count -ne $expected.Count * 3 -or $load[0].pid -notmatch '^[1-9][0-9]*$' -or
            @($load.pid | Sort-Object -Unique).Count -ne 1) {
            throw "Incomplete load data or mixed host processes: $file"
        }
    }
    foreach ($name in $expected) {
        $group = @($rows | Where-Object name -eq $name)
        if (($group.sample -join ',') -ne ((0..30) -join ',')) { throw "Missing or repeated sample: $name" }
        $cases = $group[1..30]
        $valid = @($cases | Where-Object { !$_.error -and [double]$_.ms -gt 0 -and
            [double]::IsFinite([double]$_.ms) -and ($kind -ne 'http-v2' -or $_.status -eq '200') })
        $points = if ($load) { @($load | Where-Object name -eq $name) } else { $group[0,15,30] }
        if ($load -and ($points.point -join ',') -ne 'start,middle,end') { throw "Invalid load samples: $name" }
        foreach ($point in $points) {
            foreach ($key in 'private_bytes','working_set_bytes','handles','threads') {
                if ($point.$key -notmatch '^[1-9][0-9]*$') { throw "Invalid resource sample: $name/$key" }
            }
        }
        # Per-operation deltas may be zero. Cumulative readings must never
        # go backwards, including the middle sample that is not in the delta.
        $deltas = $kind -in 'files-v2','transfer-v2'
        $cpuRows = if ($deltas) { $cases } else { $points }
        $previousCpu = 0.0
        $cpu = 0.0
        foreach ($point in $cpuRows) {
            $rawCpu = if ($deltas) { $point.host_cpu_delta_ms } else { $point.cpu_ms }
            if ([string]::IsNullOrWhiteSpace($rawCpu) -or ![double]::IsFinite([double]$rawCpu) -or
                [double]$rawCpu -lt 0 -or (!$deltas -and [double]$rawCpu -lt $previousCpu)) {
                throw "Invalid CPU sample: $name"
            }
            if ($deltas) { $cpu += [double]$rawCpu }
            $previousCpu = [double]$rawCpu
        }
        if (!$deltas) { $cpu = $previousCpu - [double]$points[0].cpu_ms }
        if (![double]::IsFinite($cpu)) { throw "Invalid CPU delta: $name" }
        $stats = [ordered]@{
            name=$name; attempts=$cases.Count; ok=$valid.Count; failed=$cases.Count-$valid.Count
            timeout=@($cases | Where-Object error -eq 'timeout').Count
            busy=@($cases | Where-Object error -eq 'busy').Count
            warmup_failed=[bool]$group[0].error -or [double]$group[0].ms -le 0 -or
                ![double]::IsFinite([double]$group[0].ms) -or ($kind -eq 'http-v2' -and $group[0].status -ne '200')
            cpu_ms=$cpu; private_bytes=[long[]]$points.private_bytes; working_set_bytes=[long[]]$points.working_set_bytes
            handles=[int[]]$points.handles; threads=[int[]]$points.threads
        }
        if ($valid.Count) {
            $ms = @([double[]]$valid.ms | Sort-Object)
            $mid = [int][math]::Floor($ms.Count/2)
            $stats.mean_ms = ($ms | Measure-Object -Average).Average
            $stats.median_ms = if ($ms.Count % 2) { $ms[$mid] } else { ($ms[$mid-1]+$ms[$mid])/2 }
            $stats.p95_ms = $ms[[math]::Ceiling(0.95*$ms.Count)-1]
            $stats.max_ms = $ms[-1]
            foreach ($field in 'request_bytes','response_bytes','requests','sample_interval_ms','accepted_ms','job_ms') {
                if ($valid[0].$field -ne '' -and $null -ne $valid[0].$field) {
                    $stats[$field] = ($valid.$field | Measure-Object -Average).Average
                }
            }
            if ($valid.Count -eq 30) { $stats.host_cpu_per_operation_ms = $cpu/30 }
        }
        [pscustomobject]$stats
    }
}
