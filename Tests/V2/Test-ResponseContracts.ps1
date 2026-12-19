#Requires -Version 7.5
# Offline. No server, network, desktop or process control.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Stage9Health.ps1"

$required = @('file','file_transfer','job','app','system','requests','ui','notice','archive_password_prompt')
$base = @{version='2.1.0';api_version=1;capabilities=$required}
$extended = $base.Clone()
$extended.capabilities = $required + 'command'
$reordered = $base.Clone()
$reordered.capabilities = @('command') + $required
$decoded = $extended | ConvertTo-Json -Compress | ConvertFrom-Json
if (!(Test-Stage9Health $base $required) -or !(Test-Stage9Health $extended $required) -or
    !(Test-Stage9Health $reordered $required $extended) -or !(Test-Stage9Health $decoded $required $extended)) {
    throw 'Valid capabilities, an extension or a reordering failed.'
}
if ((Test-Stage9Health $base $required $extended) -or (Test-Stage9Health $extended $required $base) -or
    (Test-Stage9Health $base $required $null)) {
    throw 'Capabilities changed during a reconnect.'
}
foreach ($name in $required) {
    $missing = $base.Clone()
    $missing.capabilities = @($required -cne $name)
    if (Test-Stage9Health $missing $required) { throw "Missing $name went undetected." }
}
foreach ($change in @(
    @{version='1.0.0'}, @{version=$true}, @{api_version=2}, @{api_version='1'}, @{api_version=$true},
    @{api_version=1.0}, @{capabilities=$null}, @{capabilities='ui'},
    @{capabilities=$required + 'file'}, @{capabilities=$required + ' '}, @{capabilities=$required + 1}
)) {
    $bad = $base.Clone()
    foreach ($name in $change.Keys) { $bad[$name] = $change[$name] }
    if ((Test-Stage9Health $bad $required) -or (Test-Stage9Health $base $required $bad)) {
        throw 'Invalid health response accepted.'
    }
}
Write-Output 'PASS offline version, required features and complete feature set on reconnect'

$schema = Get-Content -LiteralPath "$PSScriptRoot\..\..\Docs\V2未実装応答.schema.json" -Raw
$errorJson = '{"ok":false,"error":{"code":"not_supported","message":"fixture","retryable":false}}'
$receipt = '{"ok":true,"data":{"client_request_id":"test","endpoint":"/app","started_at":"2026-12-17T10:00:00Z","state":"failed","error_code":"not_supported"}}'
foreach ($json in $errorJson,$receipt) {
    if (!(Test-Json -Json $json -Schema $schema)) { throw 'Unsupported response did not match its schema.' }
}
foreach ($json in @(
    $errorJson.Replace('"retryable":false','"retryable":true')
    $errorJson.Replace('not_supported','not_found')
    $receipt.Replace('failed','done')
    $receipt.Replace('not_supported','not_found')
    '{"ok":true,"data":{"accepted":true}}'
)) {
    if (Test-Json -Json $json -Schema $schema -ErrorAction SilentlyContinue) {
        throw 'Unrelated reply matched the unsupported schema.'
    }
}
Write-Output 'PASS offline unsupported response and failed receipt, including five mismatches'
