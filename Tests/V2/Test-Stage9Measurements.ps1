#Requires -Version 7.5
# Offline check. Accept a completed V2 run's metadata or the original V1 pair of CSVs.
[CmdletBinding(DefaultParameterSetName='V2')]
param(
    [Parameter(Mandatory, ParameterSetName='V2')][string]$RunFile,
    [Parameter(Mandatory, ParameterSetName='V1')][string]$V1Resources,
    [Parameter(Mandatory, ParameterSetName='V1')][string]$V1Http
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$v1 = $PSCmdlet.ParameterSetName -eq 'V1'
function Read-RunCsv([string]$Name) {
    if (!$Name -or [IO.Path]::GetFileName($Name) -cne $Name -or !$Name.EndsWith('.csv')) { throw 'Invalid CSV name.' }
    Import-Csv -LiteralPath (Join-Path $dir $Name)
}
function Get-Middle([double[]]$Values) {
    if (!$Values.Length) { return $null }
    $sorted = @($Values | Sort-Object)
    $i = [int][math]::Floor($Values.Length / 2)
    if ($Values.Length % 2) { return $sorted[$i] }
    ($sorted[$i-1] + $sorted[$i]) / 2
}
if ($v1) {
    $mode = 'V1'
    $samples = @(Import-Csv -LiteralPath $V1Resources)
    $http = @(Import-Csv -LiteralPath $V1Http)
    $logs = "$root\Logs"
} else {
    $run = Get-Content -Raw -LiteralPath $RunFile | ConvertFrom-Json -DateKind String
    if ($run.completed -isnot [bool] -or !$run.completed -or !$run.exited_utc -or
        $run.port -ne 18767 -or $run.mode -notin 'Idle','Matched','Http','Startup') {
        throw 'Run incomplete, wrong port, or unknown mode.'
    }
    if (($run.pid -isnot [long] -and $run.pid -isnot [int]) -or $run.pid -lt 1 -or $run.pid -gt [int]::MaxValue) {
        throw 'Invalid measurement process ID.'
    }
    $dir = Split-Path -Parent (Resolve-Path -LiteralPath $RunFile).ProviderPath
    $mode = $run.mode
    $launched = [datetimeoffset]::Parse($run.started_utc)
    $observedUntil = [datetimeoffset]::Parse($run.observation_end_utc)
    if ($observedUntil -lt $launched -or $observedUntil -gt [datetimeoffset]::Parse($run.exited_utc)) {
        throw 'Observation time does not fit the recorded host lifetime.'
    }
    if ($mode -eq 'Startup') {
        $duration = ($observedUntil - $launched).TotalMilliseconds
        $previous = 0
        foreach ($field in 'ready_ms','health_start_ms','health_end_ms','info_start_ms','info_end_ms') {
            $value = $run.$field
            # Reject coercion of booleans and strings. Adjacent operations may
            # share a boundary, but each measured operation must take time.
            if (($value -isnot [long] -and $value -isnot [double] -and $value -isnot [int]) -or
                ![double]::IsFinite($value) -or $value -lt $previous -or $value -gt $duration -or
                ($field -notlike '*_start_ms' -and $value -eq $previous)) {
                throw "Invalid startup time: $field."
            }
            $previous = $value
        }
        [pscustomobject]@{
            mode=$mode; pid=$run.pid; ready_ms=$run.ready_ms
            health_ms=$run.health_end_ms - $run.health_start_ms; total_to_health_ms=$run.health_end_ms
            info_ms=$run.info_end_ms - $run.info_start_ms; total_to_info_ms=$run.info_end_ms
        }
        return
    }
    $samples = if ($mode -ne 'Http') { @(Read-RunCsv $run.resources) }
    $http = if ($mode -ne 'Idle') { @(Read-RunCsv $run.http) }
    $logs = "$root\Bin-V2\Logs"
}
$summary = [ordered]@{ mode=$mode }
if ($mode -ne 'Http') {
    if ($samples.Count -ne 61) { throw "Expected 61 samples, found $($samples.Count)." }
    $first = $samples[0]
    $last = $samples[-1]
    if ($first.pid -notmatch '^[1-9][0-9]*$') { throw 'Invalid resource process ID.' }
    $start = [datetimeoffset]::Parse($first.utc)
    $end = [datetimeoffset]::Parse($last.utc)
    if (!$v1 -and ($start -lt $launched -or $end -gt $observedUntil)) {
        throw 'Resource samples are outside the recorded observation.'
    }
    $maxSkew = 0
    $lastCpu = -1
    if (!$v1 -and ($run.pid -ne $first.pid -or $run.logical_cpus -ne $first.logical_cpus)) { throw 'Different target process or CPU count.' }
    for ($i=0; $i -le 60; $i++) {
        $point = $samples[$i]
        $skew = [math]::Abs([long]$point.elapsed_ms - $i * 60000L)
        $utcSkew = [math]::Abs(([datetimeoffset]::Parse($point.utc) - $start).TotalMilliseconds - $i * 60000L)
        $maxSkew = [math]::Max([double]$maxSkew, [math]::Max([double]$skew, $utcSkew))
        if (!$point.elapsed_ms -or !$point.cpu_ms -or [long]$point.cpu_ms -lt 0 -or
            $point.pid -ne $first.pid -or $point.logical_cpus -ne $first.logical_cpus -or [int]$point.logical_cpus -lt 1 -or
            [long]$point.cpu_ms -lt $lastCpu -or $maxSkew -gt 5000 -or [long]$point.private_bytes -le 0 -or
            [long]$point.working_set_bytes -le 0 -or [int]$point.handles -le 0 -or [int]$point.threads -le 0) {
            throw "Invalid target, time or resource value at minute $i."
        }
        $lastCpu = [long]$point.cpu_ms
    }
    $elapsed = [long]$last.elapsed_ms - [long]$first.elapsed_ms
    $cpu = [long]$last.cpu_ms - [long]$first.cpu_ms
    $summary.resources = [ordered]@{
        pid=[int]$first.pid; count=$samples.Count; start=$first.utc; end=$last.utc
        elapsed_ms=$elapsed; max_skew_ms=[math]::Round($maxSkew,3)
        cpu_ms=$cpu; cpu_percent=[math]::Round(100 * $cpu / $elapsed / [int]$first.logical_cpus,6)
    }
    foreach ($key in 'private_bytes','working_set_bytes','handles','threads') {
        $values = [double[]]($samples | ForEach-Object { $_.$key })
        $stats = $values | Measure-Object -Average -Maximum
        $summary.resources[$key] = [ordered]@{
            start=$values[0]; mean=[math]::Round($stats.Average,2); max=$stats.Maximum
            median_30_60=Get-Middle $values[30..60]; end=$values[60]
            every_ten_minutes=$values[0,10,20,30,40,50,60]
        }
    }

    # Require a matching listener before sampling. Counting API calls alone could mistake a missing log for idle time.
    $from = if ($v1) { $start.AddMinutes(-23) } else { $launched }
    $until = if ($v1) { $end } else { [datetimeoffset]::Parse($run.exited_utc) }
    $days = for ($d=$from.LocalDateTime.Date; $d -le $until.LocalDateTime.Date; $d=$d.AddDays(1)) {
        Get-ChildItem -LiteralPath $logs -File -Filter "wincon-$($d.ToString('yyyyMMdd'))*.jsonl" | Sort-Object Name
    }
    $events = @(foreach ($day in $days) {
        foreach ($line in Get-Content -LiteralPath $day.FullName) {
            if ($line -notmatch '^\{"timestamp":"([^"]+)"') { throw "Invalid log line in $($day.Name)." }
            $at = [datetimeoffset]::Parse($Matches[1])
            if ($at -ge $from -and $at -le $until) { $line | ConvertFrom-Json -DateKind String }
        }
    })
    $starts = @($events | Where-Object endpoint -eq 'listener')
    $stops = @($events | Where-Object endpoint -eq 'shutdown')
    if ($starts.Count -ne 1 -or !$starts[0].ok -or (!$v1 -and ($stops.Count -ne 1 -or !$stops[0].ok))) {
        throw 'Missing or ambiguous listener/shutdown evidence.'
    }
    $listenerTime = [datetimeoffset]::Parse($starts[0].timestamp)
    $requests = @($events | Where-Object { $_.endpoint -like '/*' })
    $inWindow = @($requests | Where-Object {
        $sent = [datetimeoffset]::Parse($_.timestamp)
        $sent -ge $start -and $sent -le $end
    })
    $summary.observed = [ordered]@{
        start_offset_s=[math]::Round(($start - $listenerTime).TotalSeconds,3)
        all_calls=$requests.Count; sample_calls=$inWindow.Count
        failed_calls=@($requests | Where-Object { !$_.ok }).Count
    }
    if ($mode -eq 'Idle') {
        if ($requests.Count -or [math]::Abs(($start - $listenerTime).TotalSeconds) -gt 5) { throw 'Not idle from startup.' }
    } else {
        $counts = @('/health','/file','/file/download') | ForEach-Object { @($inWindow | Where-Object endpoint -eq $_).Count }
        if ($requests.Count -ne 156 -or $requests[0].endpoint -ne '/health' -or $inWindow.Count -ne 155 -or
            ($counts -join ',') -ne '31,93,31') { throw 'HTTP mix or warmup differs from the saved run.' }
        $summary.observed.probe_offset_s = [math]::Round(([datetimeoffset]::Parse($requests[0].timestamp) - $listenerTime).TotalSeconds,3)
        $summary.observed.first_http_s = [math]::Round(([datetimeoffset]::Parse($inWindow[0].timestamp) - $start).TotalSeconds,3)
        $summary.observed.last_http_s = [math]::Round(([datetimeoffset]::Parse($inWindow[-1].timestamp) - $start).TotalSeconds,3)
        if ([math]::Abs($summary.observed.probe_offset_s - 1138.394) -gt 5 -or
            [math]::Abs($summary.observed.start_offset_s - 1365.970) -gt 5 -or
            [math]::Abs($summary.observed.first_http_s - 84.583) -gt 5) { throw 'HTTP timing differs from the saved run.' }
    }
}
if ($mode -ne 'Idle') {
    $expected = if ($v1) { 150 } else { 155 }
    if ($http.Count -ne $expected) { throw "Expected $expected HTTP rows." }
    # V1 kept the 30 samples without timestamps. V2 also records the warmup and UTC for every call.
    $firstSample = if ($v1) { 1 } else { 0 }
    $ordinal = 0
    $previousTime = $launched
    $summary.http = [ordered]@{}
    foreach ($name in 'health','info','list','read','download') {
        $endpoint = switch ($name) { health { '/health' } download { '/file/download' } default { '/file' } }
        $group = $http[$ordinal..($ordinal + 30 - $firstSample)]
        for ($i=$firstSample; $i -le 30; $i++, $ordinal++) {
            $row = $http[$ordinal]
            if ($row.name -cne $name -or $row.sample -cne [string]$i -or ![double]::IsFinite([double]$row.ms)) {
                throw "Missing, reordered or invalid HTTP sample $name/$i."
            }
            if ($v1) { continue }
            $sentAt = [datetimeoffset]::Parse($row.utc)
            if ($sentAt -lt $previousTime -or $sentAt -gt $observedUntil) {
                throw "HTTP time outside the observation or out of sequence at $name/$i."
            }
            $previousTime = $sentAt
            if ($mode -eq 'Matched') {
                $event = $inWindow[$ordinal]
                $offset = ([datetimeoffset]::Parse($event.timestamp) - $sentAt).TotalMilliseconds
                if ($event.endpoint -cne $endpoint -or $offset -lt -5000 -or $offset -gt [double]$row.ms + 5000) {
                    throw "HTTP sample and listener log disagree at $name/$i."
                }
            }
        }
        $measured = $group[($group.Count - 30)..($group.Count - 1)]
        $valid = @($measured | Where-Object { ($v1 -or ($_.status -eq '200' -and !$_.error)) -and [double]$_.ms -gt 0 })
        $result = [ordered]@{
            attempts=$measured.Count; ok=$valid.Count; failed=$measured.Count-$valid.Count
            timeout=@($measured | Where-Object error -eq 'timeout').Count
            busy=@($measured | Where-Object error -eq 'busy').Count
            # V1 did not save a warmup. V2 requires a positive time even for sample zero.
            warmup_failed=(!$v1 -and ($group[0].status -ne '200' -or [bool]$group[0].error -or
                [double]$group[0].ms -le 0))
        }
        if ($valid.Count) {
            $ms = @([double[]]$valid.ms | Sort-Object)
            $result.mean_ms = [math]::Round(($ms | Measure-Object -Average).Average,5)
            $result.median_ms = Get-Middle $ms
            $result.p95_ms = $ms[[math]::Ceiling($valid.Count * 0.95)-1]
            $result.max_ms = $ms[-1]
            $result.request_bytes = ($valid.request_bytes | Measure-Object -Average).Average
            $result.response_bytes = ($valid.response_bytes | Measure-Object -Average).Average
        }
        $summary.http[$name] = $result
    }
}
[pscustomobject]$summary
