# A successful observation run alone does not establish either real reuse case.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Evidence, [ValidateSet('All','V2')][string]$Scope = 'All')
$ErrorActionPreference = 'Stop'
$sample = Get-Content -Raw -LiteralPath $Evidence | ConvertFrom-Json -DateKind String
$pending = @()
foreach ($kind in 'PID','HWND') {
    if ($kind -eq 'PID') {
        $rows = $sample.processes
        $number = 'process_id'
        $generation = 'started_at'
        $result = $sample.pid_reuse
        $expected = 'old_status_wait_and_close_404'
    } else {
        $rows = $sample.windows
        $number = 'hwnd'
        $generation = 'window_id'
        $result = $sample.hwnd_reuse
        $expected = 'old_status_and_resize_404'
    }
    if (!$rows.Count -or !$rows[-1].$number -or !$rows[-1].$generation) { throw "Missing $kind observations" }
    # The live test stops on the first match. Both generations must appear in this run.
    $matchesSeen = @($rows | Where-Object {
        $_.$number -eq $rows[-1].$number -and $_.$generation -and $_.$generation -cne $rows[-1].$generation
    })
    if ($result -ceq 'not_observed' -and !$matchesSeen.Count) {
        if ($kind -eq 'HWND' -and $Scope -eq 'V2') {
            if ($rows.Count -lt 2 -or @($rows | Where-Object { !$_.hwnd -or !$_.window_id }).Count -or
                @($rows.hwnd | Sort-Object -Unique).Count -ne $rows.Count -or
                @($rows.window_id | Sort-Object -Unique).Count -ne $rows.Count) {
                throw 'Missing or inconsistent window recreation evidence'
            }
            if ($rows[1].stale_window_id -cne $rows[0].window_id -or $rows[1].stale_status -ne 404 -or
                $sample.fixture_pid -isnot [long] -or $sample.fixture_pid -lt 1 -or
                $rows[1].resolved_pid -ne $sample.fixture_pid) {
                throw 'UNVERIFIED old window lookup and current generation need explicit evidence'
            }
            Write-Output 'PASS old window lookup 404 and current window resolved to the fixture'
            Write-Output 'UNVERIFIED real HWND reuse deferred to V7.'
        } else { $pending += $kind }
        continue
    }
    if ($result -cne $expected -or !$matchesSeen.Count) { throw "Inconsistent $kind reuse evidence" }
    Write-Output "PASS real $kind reuse, distinct generations and stale request rejection"
}
if ($pending) { throw "UNVERIFIED: no real reuse observed for $($pending -join ', ')" }
