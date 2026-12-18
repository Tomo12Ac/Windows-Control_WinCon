#Requires -Version 7.5
# Uses 18767 only, starts Bin-V2 and two local, headless fixtures. No existing listener required.
[CmdletBinding()]
param([switch]$MeasureTiming, [switch]$Integrated)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = if ($Integrated -or $MeasureTiming) { "$root\Work-V2\ScreenHarness\Bin-V2" } else { "$root\Bin-V2" }
$hostMode = if ($Integrated -or $MeasureTiming) { '--stage9-test' } else { '--stage3-local' }
$work="$stage\Work"
$exe="$stage\Bin\WinCon.exe"
$fixtureExe="$root\Work-V2\AppFixture\WinConStage2Fixture.exe"
$http=$null
$server=$null
$fixture=$null
$fixture2=$null

function Assert-Stage3($ok,[string] $label) { if (!$ok) {throw $label} }
function Test-Listening {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 18767
}
function Start-Child3($file,$arguments) {
    $info=[Diagnostics.ProcessStartInfo]::new($file)
    $info.WorkingDirectory=Split-Path -Parent $file
    $info.UseShellExecute=$false
    $info.CreateNoWindow=$true
    $info.RedirectStandardInput=$true
    $info.RedirectStandardOutput=$true
    $info.Environment['TMP']=$info.Environment['TEMP']=[IO.Directory]::CreateDirectory("$work\Temp").FullName
    foreach ($a in $arguments){$info.ArgumentList.Add($a)}
    $p=[Diagnostics.Process]::Start($info)
    try {
        $line=$p.StandardOutput.ReadLineAsync()
        Assert-Stage3 ($line.Wait(15000) -and $line.Result -eq 'READY') "Start failure $file PID $($p.Id)"
        $p
    } catch { $p.StandardInput.Close(); $p.Dispose(); throw }
}
function Stop-Child3($p) {
    if (!$p) {return}
    try {
        if (!$p.HasExited) { $p.StandardInput.Close() }
        Assert-Stage3 ($p.WaitForExit(20000)) "Test process $($p.Id) survived"
    } finally { $p.Dispose() }
}
function Stop-Host3 {
    if($script:http){ $script:http.Dispose(); $script:http=$null }
    if($script:server){ Stop-Child3 $script:server; $script:server=$null }
    Assert-Stage3 (!(Test-Listening)) '18767 not released'
}
function Start-Host3 {
    Assert-Stage3 (!(Test-Listening)) '18767 in use'
    $script:server=Start-Child3 $exe @($hostMode,"$($fixture.Id)","$($fixture2.Id)")
    $handler=[Net.Http.HttpClientHandler]::new()
    $handler.UseProxy=$false
    $handler.AllowAutoRedirect=$false
    $script:http=[Net.Http.HttpClient]::new($handler)
    $script:http.Timeout=[TimeSpan]::FromSeconds(20)
    $address=@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object Port -eq 18767)
    Assert-Stage3 ($address.Count -eq 1) 'Unexpected listener'
    $script:http.BaseAddress="http://$($address[0].Address):18767/"
    $health=Receive-Stage3 ($http.GetAsync('/health'))
    Assert-Stage3 ('process' -in $health.data.capabilities) 'Missing capability'
    if ($Integrated -or $MeasureTiming) {
        Assert-Stage3 ('system' -in $health.data.capabilities -and 'ui' -in $health.data.capabilities) 'Expected the integrated host.'
    }
}
function Receive-Stage3($task,[string]$expected='') {
    $response=$task.GetAwaiter().GetResult()
    try {
        $body=$response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $v=$body | ConvertFrom-Json -DateKind String
        $codes=@{invalid_request=400;not_found=404;internal=500;timeout=504;busy=409}
        if($expected) {
            Assert-Stage3 (!$v.ok -and $v.error.code -ceq $expected -and [int]$response.StatusCode -eq $codes[$expected] -and
                $v.error.retryable -eq ($expected -in 'busy','timeout')) "Expected $expected got $body"
        }else{Assert-Stage3 ($v.ok -and [int]$response.StatusCode -eq 200) "Unexpected response $body"}
        $v
    } finally { $response.Dispose() }
}
try {
    Assert-Stage3 (!(Test-Listening)) '18767 already in use'
    $fixture=Start-Child3 $fixtureExe @('--headless')
    $fixture2=Start-Child3 "$root\Work-V2\ProcessFixture\WinConStage3Fixture.exe" @('load')
    Start-Host3
    if ($MeasureTiming) {
        . "$PSScriptRoot\Measure-Process.ps1"
        return
    }
    $query="/process?process_id=$($fixture2.Id)"
    $idle=(Receive-Stage3 ($http.GetAsync($query))).data.processes[0]
    Assert-Stage3 ($idle.process_id -eq $fixture2.Id -and $idle.process_name -ceq 'WinConStage3Fixture' -and $idle.working_set_bytes -gt 0 -and
        $idle.private_bytes -gt 0 -and $null -ne $idle.cpu_percent) 'Missing default values'
    $fixture2.StandardInput.WriteLine('fixed')
    $ack=$fixture2.StandardOutput.ReadLineAsync()
    Assert-Stage3 ($ack.Wait(3000) -and $ack.Result -eq 'fixed') 'Load fixture'
    $load=$http.GetAsync('/process?metrics=cpu,gpu&sort=gpu&limit=1')
    $memory=(Receive-Stage3 ($http.GetAsync("$query&metrics=memory"))).data
    $row=$memory.processes[0]
    Assert-Stage3 ($memory.sample_interval_ms -eq 0 -and $row.working_set_bytes -gt 0 -and
        $null -eq $row.cpu_percent -and $null -eq $row.gpu_percent) 'Memory-only response'
    Start-Sleep -Milliseconds 25
    $fresh=(Receive-Stage3 ($http.GetAsync("$query&metrics=memory"))).data
    Assert-Stage3 ($fresh.processes[0].process_id -eq $fixture2.Id -and
        [datetimeoffset]$fresh.sampled_at -gt [datetimeoffset]$memory.sampled_at -and
        !$fresh.PSObject.Properties['cached']) 'Repeated PID lookup must take a new measurement'
    $null=Receive-Stage3 ($http.GetAsync("$query&metrics=memory&max_age_ms=2000")) invalid_request
    Write-Output 'PASS fresh per-PID samples, cache option rejected'
    $data=(Receive-Stage3 $load).data
    $peak=$data.processes[0]
    Assert-Stage3 ($data.total_count -eq 2 -and $data.processes.Count -eq 1 -and
        $peak.process_id -eq $fixture2.Id -and $peak.gpu_id -and $peak.gpu_engine -and
        $null -eq $peak.working_set_bytes -and $null -eq $peak.private_bytes -and
        $peak.cpu_percent -gt $idle.cpu_percent -and $peak.gpu_percent -gt 0 -and
        $peak.gpu_percent -gt $idle.gpu_percent) 'Load response'
    Write-Output "PASS idle CPU=$($idle.cpu_percent) GPU=$($idle.gpu_percent) -> load CPU=$($peak.cpu_percent) GPU=$($peak.gpu_percent) engine=$($peak.gpu_engine)"
    $cpu=$http.GetAsync("$query&metrics=cpu")
    $gpu=$http.GetAsync("$query&metrics=gpu")
    $c=(Receive-Stage3 $cpu).data.processes[0]
    $g=(Receive-Stage3 $gpu).data.processes[0]
    Assert-Stage3 ($null -ne $c.cpu_percent -and $null -eq $c.gpu_percent -and $null -eq $c.working_set_bytes -and
        $null -eq $g.cpu_percent -and $null -ne $g.gpu_percent -and $null -eq $g.private_bytes) 'Single metrics'
    $fixture2.StandardInput.WriteLine('idle')
    $null=Receive-Stage3 ($http.GetAsync('/process?metrics=memory&sort=cpu')) invalid_request
    $null=Receive-Stage3 ($http.GetAsync('/process?metrics=cpu,cpu')) invalid_request
    $status=[Net.Http.StringContent]::new((@{op='status';process_id=$fixture.Id} | ConvertTo-Json),[Text.Encoding]::UTF8,'application/json')
    try {
        $app=(Receive-Stage3 ($http.PostAsync('/app',$status))).data
        Assert-Stage3 ($app.process_id -eq $fixture.Id -and $app.process_name -ceq 'WinConStage2Fixture' -and $false -eq $app.is_protected) 'Fixture status'
    } finally { $status.Dispose() }
    Write-Output 'PASS independent queries, memory 0ms, single metrics, sort/limit, invalid selection and app status'
} finally {
    try { Stop-Host3 } finally {
        try { Stop-Child3 $fixture2 } finally { Stop-Child3 $fixture }
    }
}
