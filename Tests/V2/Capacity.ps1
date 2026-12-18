# Use the same configuration and disposable target as the file integration tests.
if ($Suite -ne 'Capacity' -or $base -ne "$stage\Work\Stage7Fixture" -or
    $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") { throw 'Use Test-Files.ps1 -Suite Capacity.' }
function Start-HeldUpload([string]$Path, [string]$Id) {
    $uri = [uri]$origin
    $socket = [Net.Sockets.TcpClient]::new()
    try {
        $socket.Connect([ipaddress]::Parse($uri.Host),18767)
        $url = '/file/upload?path=' + [uri]::EscapeDataString($Path)
        if ($Id) { $url += "&client_request_id=$Id" }
        $message = ("POST $url HTTP/1.1","Host: $($uri.Authority)",'Content-Type: application/octet-stream',
            'Content-Length: 10','','x') -join [Environment]::NewLine
        $socket.GetStream().Write([Text.Encoding]::ASCII.GetBytes($message))
        return $socket
    } catch { $socket.Dispose(); throw }
}
$held = $null
$original = "$base\test.bin"
$unused = "$base\never-written.bin"
$gold = [byte[]](11,22,33)
[IO.File]::WriteAllBytes($original,$gold)
try {
    $held = Start-HeldUpload $original 'held'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (![IO.Directory]::GetFiles("$stage\Work\Temp").Length) {
        if ($watch.Elapsed.TotalSeconds -gt 5) { throw 'No pending ID upload.' }
        Start-Sleep -Milliseconds 20
    }
    $null = Invoke-FileCheck @{op='write';path=$unused;text='new';client_request_id='other'} 409
    $null = Send-FileBytes $unused $gold 'other' 409
    $null = Get-FileReply '/requests?client_request_id=other' 404
    $repeat = (Send-FileBytes $original ([byte[]]::new(10)) 'held').data
    if ($repeat.state -ne 'running' -or (Test-Path -LiteralPath $unused)) { throw 'Active history was evicted.' }
    Write-Output 'PASS full history: active record retained, new IDs refused, no additional write'
} finally {
    if ($held) { $held.Dispose() }
}
$watch = [Diagnostics.Stopwatch]::StartNew()
do {
    $pending = (Get-FileReply '/requests?client_request_id=held').data
    if ($pending.state -eq 'failed') { break }
    Start-Sleep -Milliseconds 25
} while ($watch.Elapsed.TotalSeconds -lt 5)
if ($pending.state -ne 'failed') { throw 'Failed receipt was not completed.' }
$null = Send-FileBytes $unused $gold 'other'
$null = Get-FileReply '/requests?client_request_id=held' 404
Assert-FileContent $unused $gold
Assert-FileContent $original $gold
Write-Output 'PASS completed receipts can be replaced, original file unchanged'

# The general request limit and the history capacity are independent.
Stop-FileHost
$settings.request_count_limit = 8
[IO.File]::WriteAllText("$stage\Config\WinCon.json", ($settings | ConvertTo-Json -Depth 8))
Start-FileHost @{max_concurrent_requests=2}
$layout = (Get-FileReply '/screen/monitors').data
if ($layout.monitors.Count -ne 1 -or $layout.monitors[0].width -ne 640 -or
    $layout.monitors[0].height -ne 360) { throw 'Expected the synthetic desktop.' }
$calls = @(
    @{route='/file'; status=200; state='done'; body=@{op='write';path="$base\saved.txt";text='ok';client_request_id='saved-file'}}
    @{route='/input'; status=200; state='done'; body=@{op='move';monitor=0;width=640;height=360;x=12;y=16
        layout_fingerprint=$layout.layout_fingerprint;client_request_id='saved-input'}}
    @{route='/app'; status=404; state='failed'; body=@{op='resize_window';window_id='expired';width=450;height=260
        client_request_id='saved-app'}}
)
foreach ($call in $calls) {
    $null = Invoke-FileCheck $call.body $call.status $call.route
    $receipt = (Invoke-FileCheck $call.body 200 $call.route).data
    if ($receipt.state -ne $call.state -or $receipt.endpoint -cne $call.route) { throw "Missing prior result: $($call.route)" }
    $call.started = $receipt.started_at
}
$held = $other = $null
$second = "$base\unfinished.bin"
try {
    $held = Start-HeldUpload $original 'saturated'
    $other = Start-HeldUpload $second ''
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (![IO.Directory]::GetFiles("$stage\Work\Temp").Length -or ![IO.Directory]::GetFiles($base,'.wincon-*.tmp').Length) {
        if ($watch.Elapsed.TotalSeconds -gt 5) { throw 'Two active transfers did not fill both slots.' }
        Start-Sleep -Milliseconds 20
    }
    $busy = Invoke-FileCheck @{op='info';path=$original} 409
    if (!$busy.data.reason -or (Get-FileReply '/requests?client_request_id=saturated').data.state -ne 'running') {
        throw 'A saturated host did not return its busy reason or active receipt.'
    }
    foreach ($call in $calls) {
        $response = Invoke-FileCheck $call.body 409 $call.route
        $receipt = (Get-FileReply "/requests?client_request_id=$($call.body.client_request_id)").data
        if (!$response.error.retryable -or !$response.data.reason -or $receipt.endpoint -cne $call.route -or
            $receipt.state -ne $call.state -or $receipt.started_at -ne $call.started) {
            throw "Unexpected saturated replay: $($call.route)"
        }
    }
    $released = Invoke-FileCheck @{op='release_all'} 200 '/input'
    if ($released.data.remaining_count -ne 0) { throw 'Synthetic input release was blocked by saturation.' }
    Write-Output 'PASS saturated file, input and app replays busy, original receipts preserved, release_all available'
    $null = Get-FileReply '/health'
    $stop = Invoke-FileCheck @{op='stop'} 200 '/system'
    if (!$stop.data.accepted -or $server.HasExited) { throw 'Normal shutdown was not accepted or did not drain.' }
    $null = Get-FileReply '/health' 409
    if ($server.HasExited) { throw 'The host exited before the active uploads were closed.' }
} finally {
    if ($held) { $held.Dispose() }
    if ($other) { $other.Dispose() }
}
if (!$server.WaitForExit(15000) -or $server.ExitCode -ne 0 -or (Get-FileListener) -or
    (Test-Path -LiteralPath $second)) { throw 'The saturated test host failed to drain.' }
Assert-FileContent $original $gold
Write-Output 'PASS both request slots full, normal calls busy, history and health available, stop accepted and drained'
