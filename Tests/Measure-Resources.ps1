#Requires -Version 7.0
# Sample a single local WinCon process. Minute 0 and the final minute are both included.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int] $ProcessId,
    [ValidateRange(1,1440)][int] $Minutes = 60
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$process = Get-Process -Id $ProcessId
if ($process.Path -notin @("$root\Bin\WinCon.exe", "$root\Bin-V2\Bin\WinCon.exe")) {
    throw 'Expected the local production or development WinCon process.'
}
$started = $process.StartTime
$dir = Join-Path $root 'Work-V2\Measurements'
[void][IO.Directory]::CreateDirectory($dir)
$csv = Join-Path $dir ("resources-{0}-{1}.csv" -f $ProcessId, [guid]::NewGuid().ToString('N'))
Write-Output $csv
$clock = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -le $Minutes; $i++) {
    $wait = 60000L * $i - $clock.ElapsedMilliseconds
    if ($wait -gt 0) { Start-Sleep -Milliseconds $wait }
    $process.Refresh()
    if ($process.HasExited -or $process.StartTime -ne $started) { throw 'Measured process exited.' }
    $elapsed = $clock.ElapsedMilliseconds
    if ($elapsed - 60000L * $i -gt 5000) { throw 'Sample missed by over five seconds.' }
    [pscustomobject]@{
        utc = [datetime]::UtcNow.ToString('o')
        elapsed_ms = $elapsed
        pid = $ProcessId
        cpu_ms = [long]$process.TotalProcessorTime.TotalMilliseconds
        logical_cpus = [Environment]::ProcessorCount
        working_set_bytes = $process.WorkingSet64
        private_bytes = $process.PrivateMemorySize64
        handles = $process.HandleCount
        threads = $process.Threads.Count
    } | Export-Csv -LiteralPath $csv -Append
}
Write-Output "Completed $($Minutes + 1) samples."
