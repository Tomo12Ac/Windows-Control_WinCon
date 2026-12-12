[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $InteractiveUser
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'Bin\WinCon.exe'
$configRoot = Join-Path $PSScriptRoot 'Config'
$config = Join-Path $configRoot 'WinCon.json'
if (-not (Test-Path -LiteralPath $config -PathType Leaf)) {
    $config = Join-Path $configRoot 'WinCon.example.json'
}
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw 'Build-WinCon.ps1 must finish before installation.'
}
$installed = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
$port = $installed.port
if (($port -isnot [int] -and $port -isnot [long]) -or $port -lt 1 -or $port -gt 65535) {
    throw 'The configured port must be an integer between 1 and 65535.'
}

$taskName = 'MuseControl.WinCon.V1'
$ruleName = 'MuseControl.WinCon.V1.Tailscale'
if (-not $PSCmdlet.ShouldProcess($InteractiveUser, "Register $taskName and the Tailscale inbound rule for TCP $port")) {
    return
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run installation in an elevated PowerShell session.'
}
$adapters = @(Get-NetAdapter -IncludeHidden | Where-Object InterfaceDescription -Like 'Tailscale Tunnel*')
if ($adapters.Count -ne 1) {
    throw 'Exactly one Tailscale tunnel adapter must be present for installation.'
}

$taskAction = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $PSScriptRoot
$taskTrigger = New-ScheduledTaskTrigger -AtLogOn -User $InteractiveUser
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $InteractiveUser -LogonType Interactive -RunLevel Limited
$taskSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)

$existingTask = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
if ($existingTask -and @($existingTask.Actions.Execute).Where({ $_ -ne $exe }).Count) {
    throw 'A task with the same name belongs to another installation.'
}
$existingRule = Get-NetFirewallRule -Name $ruleName -PolicyStore PersistentStore -ErrorAction SilentlyContinue
if ($existingRule -and $existingRule.Description -ne 'MuseControl WinCon V1') {
    throw 'A firewall rule with the same name belongs to another installation.'
}

$firewallSettings = @{
    Name = $ruleName
    PolicyStore = 'PersistentStore'
    Description = 'MuseControl WinCon V1'
    Direction = 'Inbound'
    Action = 'Allow'
    Enabled = 'True'
    Profile = 'Any'
    Protocol = 'TCP'
    LocalPort = [string] $port
    RemoteAddress = '100.64.0.0/10'
    Program = $exe
    InterfaceAlias = $adapters[0].Name
    EdgeTraversalPolicy = 'Block'
}
$createdRule = $false
try {
    if ($existingRule) {
        Set-NetFirewallRule @firewallSettings
    } else {
        New-NetFirewallRule @firewallSettings -DisplayName 'MuseControl WinCon over Tailscale' | Out-Null
        $createdRule = $true
    }
    Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $taskAction -Trigger $taskTrigger `
        -Principal $taskPrincipal -Settings $taskSettings -Force | Out-Null
} catch {
    if ($createdRule) {
        Remove-NetFirewallRule -Name $ruleName -PolicyStore PersistentStore
    }
    throw
}
