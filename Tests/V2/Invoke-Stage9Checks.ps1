#Requires -Version 7.5
# Non-interactive checks only. Never use the live V1, change settings, or operate the real desktop.
[CmdletBinding(DefaultParameterSetName='Saved')]
param(
    [Parameter(Mandatory,ParameterSetName='Saved')][string]$IdleRun,
    [Parameter(Mandatory,ParameterSetName='Saved')][string]$MatchedRun,
    [Parameter(Mandatory,ParameterSetName='Collect')][switch]$Measure,
    [Parameter(Mandatory,ParameterSetName='Short')][switch]$ShortChecks,
    [Parameter(ParameterSetName='Saved')][Parameter(ParameterSetName='Collect')][string]$WaitCsv,
    [Parameter(ParameterSetName='Saved')][Parameter(ParameterSetName='Collect')][switch]$MeasurementsOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
function Assert-TestPortFree {
    if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 18767) {
        throw '18767 in use. No tests started on this host.'
    }
}
Assert-TestPortFree
if ($PSCmdlet.ParameterSetName -eq 'Short') {
    if (!$ShortChecks) { throw 'Use -ShortChecks for the short functional checks.' }
} else {
    if ($WaitCsv) {
        $waiting = & "$PSScriptRoot\Test-TimingSeries.ps1" -Csv $WaitCsv
        if (!$waiting.integrated_32_verified -or $waiting.dll_sha256 -ne (Get-FileHash -LiteralPath "$root\Bin-V2\Bin\WinCon.dll").Hash) {
            throw 'Expected both wait phases on the current integrated host.'
        }
        Write-Output 'PASS dedicated fixture 31 + 32 waiting checks, current integrated build'
    }
    if ($PSCmdlet.ParameterSetName -eq 'Collect') {
        if (!$Measure) { throw 'Use -Measure to start two new observations.' }
        # Pass paths directly so an older CSV or an unrelated run can never be selected by time.
        & "$PSScriptRoot\Measure-Stage9.ps1" -Mode Idle -RunFile ([ref]$IdleRun)
        Assert-TestPortFree
        & "$PSScriptRoot\Measure-Stage9.ps1" -Mode Matched -RunFile ([ref]$MatchedRun)
        Assert-TestPortFree
    }
    $idle = Get-Content -LiteralPath $IdleRun -Raw | ConvertFrom-Json -DateKind String
    $matched = Get-Content -LiteralPath $MatchedRun -Raw | ConvertFrom-Json -DateKind String
    if ($idle.mode -ne 'Idle' -or $matched.mode -ne 'Matched' -or $idle.pid -eq $matched.pid -or
        [datetimeoffset]::Parse($idle.exited_utc) -gt [datetimeoffset]::Parse($matched.started_utc)) {
        throw 'Expected independent, consecutive idle and matched runs.'
    }
    if ($idle.host_mode -ne '--stage9' -or $matched.host_mode -ne '--stage9') {
        throw 'Earlier host modes cannot serve as integrated stage 9 evidence.'
    }
    $hostFiles = @{
        dll_sha256 = "$root\Bin-V2\Bin\WinCon.dll"
        common_config_sha256 = "$root\Bin-V2\Config\WinCon.json"
        v2_config_sha256 = "$root\Bin-V2\Config\WinCon.V2.json"
    }
    # Both observations must have the same evidence. Never fill missing hashes from the current files.
    if ('exe_sha256' -in $idle.PSObject.Properties.Name -or 'exe_sha256' -in $matched.PSObject.Properties.Name) {
        $hostFiles.exe_sha256 = "$root\Bin-V2\Bin\WinCon.exe"
    } else {
        Write-Warning 'Earlier stage 9 pair: DLL and configuration hashes available, executable hash not recorded.'
    }
    foreach ($key in $hostFiles.Keys) {
        if (!$idle.$key -or $idle.$key -ne $matched.$key) { throw "Run conditions differ: $key" }
        if ((Get-FileHash -LiteralPath $hostFiles[$key]).Hash -ne $idle.$key) { throw "Different current build or settings: $key" }
    }
    if ($WaitCsv -and $waiting.dll_sha256 -ne $idle.dll_sha256) { throw 'Waiting and idle builds differ.' }
    if (!$idle.logical_cpus -or $idle.logical_cpus -ne $matched.logical_cpus) { throw 'Run conditions differ: logical CPUs' }
    foreach ($file in $IdleRun,$MatchedRun) {
        $result = & "$PSScriptRoot\Test-Stage9Measurements.ps1" -RunFile $file
        if ($result.observed.failed_calls -or $result.resources.count -ne 61) { throw "Bad series: $file" }
        if ($result.mode -eq 'Matched') {
            foreach ($group in $result.http.Values) {
                if ($group.ok -ne 30 -or $group.warmup_failed) { throw 'Unexpected HTTP failure.' }
            }
        }
        Write-Output "PASS $($result.mode) 61 points, $($result.observed.sample_calls) calls"
    }
    if ($MeasurementsOnly) { return }
}
$failed = [Collections.Generic.List[string]]::new()
$unverified = [Collections.Generic.List[string]]::new()
function Invoke-Check([string]$Name,[scriptblock]$Action) {
    Assert-TestPortFree
    Write-Output "START $Name $([datetime]::Now.ToString('s'))"
    try {
        $incomplete = $false
        $reportedFailure = $false
        & $Action | ForEach-Object {
            if ($_ -is [string]) {
                if ($_ -match '^\s*(UNVERIFIED|SKIP|SKIPPED)\b') { $incomplete = $true }
                if ($_ -match '^\s*(FAIL|FAILED)\b') { $reportedFailure = $true }
            }
            Write-Output $_
        }
        if ($reportedFailure) { throw 'A check reported a failure.' }
        if ($incomplete) {
            $unverified.Add($Name)
            Write-Output "UNVERIFIED suite $Name"
        } else {
            Write-Output "PASS suite $Name"
        }
    } catch {
        if ($_.Exception.Message -match '^\s*UNVERIFIED\b') {
            $unverified.Add($Name)
            Write-Output "UNVERIFIED suite $Name $($_.Exception.Message)"
        } else {
            $failed.Add($Name)
            Write-Output "FAIL $Name $($_.Exception.Message) $($_.ScriptStackTrace)"
        }
    }
    Assert-TestPortFree
}
function Assert-ChecksComplete {
    if ($failed.Count -or $unverified.Count) {
        throw "Checks incomplete. Failed: [$($failed -join ', ')]. Unverified: [$($unverified -join ', ')]."
    }
}
# AppSmoke operates real programs even under ScreenHarness. Keep it out of both suites.
$screenChecks = @('InputSmoke','FileSmoke','SpeedSmoke','UiSmoke','CoordinateSmoke','MixedDpi')
Invoke-Check 'response-contracts' { & "$PSScriptRoot\Test-ResponseContracts.ps1" }
if ($ShortChecks) {
    Invoke-Check 'files' { & "$PSScriptRoot\Test-Files.ps1" -Suite Files }
    Invoke-Check 'hash-change' { & "$PSScriptRoot\Test-Files.ps1" -Suite HashChange }
} else {
    Invoke-Check 'integration' { & "$PSScriptRoot\Test-Files.ps1" -Suite All }
    Invoke-Check 'capacity' { & "$PSScriptRoot\Test-Files.ps1" -Suite Capacity }
    Invoke-Check 'retention' { & "$PSScriptRoot\Test-Files.ps1" -Suite Retention }
    $screenChecks += 'ExpirySmoke'
}
Invoke-Check 'rebind' { & "$PSScriptRoot\Test-Files.ps1" -Suite Rebind -WithCapture }
if (!$ShortChecks) { Invoke-Check 'lifecycle' { & "$PSScriptRoot\Test-Files.ps1" -Suite Lifecycle } }
foreach ($test in $screenChecks) {
    Invoke-Check $test {
        $selection = @{ $test = $true }
        & "$PSScriptRoot\Test-Screen.ps1" @selection
    }
}
if ($ShortChecks) {
    Assert-ChecksComplete
    Write-Output 'PASS short functional checks only. Measurements, full integration, live tests (including AppSmoke) and release acceptance not evaluated.'
    return
}
Invoke-Check 'process' { & "$PSScriptRoot\Test-Process.ps1" -Integrated }
Invoke-Check 'comparison' { & "$PSScriptRoot\Test-Screen.ps1" -MeasureComparisons }
Invoke-Check 'transfer-timing' { & "$PSScriptRoot\Test-Files.ps1" -Suite TransferTiming }
Invoke-Check 'file-timing' { & "$PSScriptRoot\Test-Files.ps1" -Suite Timing }
Invoke-Check 'process-timing' { & "$PSScriptRoot\Test-Process.ps1" -MeasureTiming }
Invoke-Check 'package-rollback' { & "$PSScriptRoot\Test-ReleaseLayout.ps1" }
Assert-ChecksComplete
Write-Output 'PASS automated checks only. Live tests (including AppSmoke) and release acceptance not evaluated.'
