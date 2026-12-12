[CmdletBinding()]
param([switch] $StopOnly, [switch] $CheckApi)

$ErrorActionPreference = 'Stop'
$windows = Split-Path -Parent $PSScriptRoot
$built = Join-Path $windows 'Bin'
if (-not (Test-Path -LiteralPath (Join-Path $built 'WinCon.exe') -PathType Leaf)) {
    throw 'Run Build-WinCon.ps1 first.'
}
if (Get-Process -Name WinCon -ErrorAction SilentlyContinue) {
    throw 'Stop the existing WinCon process before running the isolated deployment test.'
}
$stage = Join-Path $windows ('Work\Tests\SystemLive-' + [Guid]::NewGuid().ToString('N'))
$configuration = Join-Path $stage 'Config'
[void][IO.Directory]::CreateDirectory($configuration)
[void][IO.Directory]::CreateDirectory((Join-Path $stage 'Work'))
$template = Join-Path $configuration 'WinCon.example.json'
Copy-Item -LiteralPath (Join-Path $windows 'Config\WinCon.example.json') -Destination $template
Copy-Item -LiteralPath $built -Destination (Join-Path $stage 'Bin') -Recurse
$executable = (Resolve-Path -LiteralPath (Join-Path $stage 'Bin\WinCon.exe')).Path
$port = (Get-Content -LiteralPath $template -Raw -Encoding UTF8 | ConvertFrom-Json).port
$tailscale = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Tailscale\tailscale.exe'
$status = & $tailscale status --json --peers=false | ConvertFrom-Json
$address = @($status.Self.TailscaleIPs | Where-Object { $_ -notmatch ':' }) | Select-Object -First 1
if ($status.BackendState -ne 'Running' -or -not $address) {
    throw 'The Windows PC has no active Tailscale IPv4 address.'
}
$baseUri = "http://${address}:$port"
if (Get-NetTCPConnection -LocalAddress $address -LocalPort $port -State Listen -ErrorAction SilentlyContinue) {
    throw 'The Tailscale listener address is already in use.'
}

function Find-ProbeProcesses {
    @(Get-Process -Name WinCon -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $executable })
}

function Wait-ProbeHealth([string] $RestartId) {
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    do {
        $health = $null
        try {
            $health = Invoke-RestMethod "$baseUri/health" -NoProxy -TimeoutSec 2
        } catch {
        }
        if ($health.ok -and (-not $RestartId -or $health.data.last_restart.restart_id -eq $RestartId)) {
            $owners = @(Get-NetTCPConnection -LocalAddress $address -LocalPort $port -State Listen)
            $probes = @(Find-ProbeProcesses)
            if ($owners.Count -ne 1 -or $owners[0].OwningProcess -notin $probes.Id) {
                throw 'The health reply did not come from a process owned by this test.'
            }
            return [pscustomobject]@{ ProcessId = $owners[0].OwningProcess; Health = $health.data }
        }
        Start-Sleep -Milliseconds 250
    } until ([DateTime]::UtcNow -ge $deadline)
    throw "Health did not return the expected restart result within 40 seconds."
}

function Invoke-SystemAction([string] $Operation) {
    Invoke-RestMethod "$baseUri/system" -Method Post -NoProxy -TimeoutSec 4 -ContentType 'application/json' `
        -Body (@{ op = $Operation } | ConvertTo-Json -Compress)
}

$launcher = Start-Process -FilePath $executable -WorkingDirectory $stage -WindowStyle Hidden -PassThru
try {
    $current = Wait-ProbeHealth
    if ($launcher.Id -ne $current.ProcessId -or 'system' -notin $current.Health.capabilities) {
        throw 'The started WinCon did not expose its own lifecycle endpoint.'
    }
    if ($CheckApi) {
        & (Join-Path $PSScriptRoot 'Test-MuseApi.ps1') -BaseUri $baseUri
    }
    $actions = if ($StopOnly) { @() } else { @('restart', 'restart_force') }
    foreach ($action in $actions) {
        $accepted = Invoke-SystemAction $action
        $id = $accepted.data.restart_id
        if (-not $accepted.ok -or -not $accepted.data.accepted -or -not $id) {
            throw "The $action request was not accepted."
        }
        $next = Wait-ProbeHealth $id
        if ($next.ProcessId -eq $current.ProcessId) {
            throw "The $action response came from the predecessor."
        }
        $current = $next
        Write-Output "PASS $action accepted, new Windows process, and matching restart ID."
    }
    $final = Get-Process -Id $current.ProcessId
    $null = $final.Handle
    $accepted = Invoke-SystemAction 'stop'
    if (-not $accepted.ok -or -not $accepted.data.accepted) {
        throw 'The standalone process did not accept the stop.'
    }
    if (-not $final.WaitForExit(12000)) {
        throw 'The standalone process did not exit within 12 seconds.'
    }
    if ($final.ExitCode -ne 0) {
        throw "The standalone process exited with code $($final.ExitCode)."
    }
    Start-Sleep -Seconds 3
    if (Find-ProbeProcesses) {
        throw 'A WinCon process restarted unexpectedly after stop.'
    }
    Write-Output 'PASS clean stop and no spontaneous standalone restart.'
} finally {
    foreach ($remaining in @(Find-ProbeProcesses)) {
        if (-not $remaining.HasExited) {
            Stop-Process -InputObject $remaining
            [void] $remaining.WaitForExit(5000)
        }
    }
}
