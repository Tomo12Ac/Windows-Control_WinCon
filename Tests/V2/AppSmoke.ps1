# Run only with the isolated stage 9 ScreenHarness from Test-Screen.ps1.
# Live test. The simulated display does not isolate operating-system processes.
if (!$AppSmoke -or $mode -ne '--stage9-test' -or !$server -or $server.HasExited -or
    $server.Path -ne "$root\Work-V2\ScreenHarness\Bin-V2\Bin\WinCon.exe") {
    throw 'Use Test-Screen.ps1 -AppSmoke.'
}
if ('command' -notin $health.data.capabilities -or 'app' -notin $health.data.capabilities) {
    throw 'Unexpected capabilities for the integrated endpoints.'
}
Write-Output 'PASS synthetic app response shapes and foreground decision (fixture startup)'
$schema = Get-Content -LiteralPath "$root\Docs\V2未実装応答.schema.json" -Raw
foreach ($nonMatch in @(
    '{"ok":false,"error":{"code":"not_supported","message":"test","retryable":true}}'
    '{"ok":true,"data":{"client_request_id":"test","endpoint":"/app","started_at":"2026-12-17T10:00:00Z","state":"done","error_code":"not_supported"}}'
    '{"ok":true,"data":{"accepted":true}}'
)) {
    if (Test-Json -Json $nonMatch -Schema $schema -ErrorAction SilentlyContinue) {
        throw 'The unsupported-response schema accepted an unrelated reply.'
    }
}
function Read-ContractReply([string]$Path, [int]$Status, [string]$Json, [string]$MediaType = 'application/json') {
    $content = $null
    $response = $null
    try {
        if ($PSBoundParameters.ContainsKey('Json')) {
            # Raw JSON keeps duplicate keys, malformed input and property order intact.
            $content = [Net.Http.StringContent]::new($Json, [Text.Encoding]::UTF8, ($MediaType ? $MediaType : 'text/plain'))
            if (!$MediaType) { $content.Headers.ContentType = $null }
            $response = $http.PostAsync($Path, $content).GetAwaiter().GetResult()
        } else {
            $response = $http.GetAsync($Path).GetAwaiter().GetResult()
        }
        $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $reply = $text | ConvertFrom-Json -DateKind String
        if ([int]$response.StatusCode -ne $Status -or $reply.ok -isnot [bool] -or $reply.ok -ne ($Status -eq 200)) {
            throw "Expected HTTP $Status on $Path, got $([int]$response.StatusCode): $text"
        }
        if ($Status -eq 501) {
            if (!(Test-Json -Json $text -Schema $schema)) { throw 'Unexpected unsupported reply' }
        } elseif ($Status -ne 200) {
            $expected = @{400='invalid_request';404='not_found'}[$Status]
            if (!$expected -or $reply.error.code -cne $expected -or
                $reply.error.retryable -isnot [bool] -or $reply.error.retryable) {
                throw "Unexpected error on $Path"
            }
        }
        return $reply.data
    } finally {
        if ($response) { $response.Dispose() }
        if ($content) { $content.Dispose() }
    }
}
function Send-Json([string]$Path, [string]$Json) {
    $content = [Net.Http.StringContent]::new($Json, [Text.Encoding]::UTF8, 'application/json')
    try {
        $response = $http.PostAsync($Path, $content).GetAwaiter().GetResult()
        try {
            $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            return @{ Status = [int]$response.StatusCode; Reply = ($text | ConvertFrom-Json -DateKind String) }
        } finally { $response.Dispose() }
    } finally { $content.Dispose() }
}

foreach ($route in '/app','/command') {
    # Both endpoints must be reached through WinConHttp's common content-type check.
    $null = Read-ContractReply $route 400 '{"op":"list"}' 'text/plain'
    $null = Read-ContractReply $route 400 '{"op":"list"}' ''
    foreach ($bad in '', '{', '[]', '{"client_request_id":"a","client_request_id":"b"}', '{"client_request_id":" "}') {
        $null = Read-ContractReply $route 400 $bad
    }
}
$null = Read-ContractReply '/unknown-endpoint' 404 '{}'
$null = Read-ContractReply '/command' 400 '{}'
$command = Send-Json '/command' '{"shell":"cmd","command":"echo wincon-smoke","client_request_id":"command-smoke"}'
if ($command.Status -ne 200 -or !$command.Reply.ok -or $command.Reply.data.kind -cne 'command' -or
    $command.Reply.data.outcome -cne 'succeeded' -or $command.Reply.data.stdout -notmatch 'wincon-smoke') {
    throw 'Command execution failed.'
}
$jobId = $command.Reply.data.job_id
$jobs = $http.GetStringAsync('/job?client_request_id=command-smoke').GetAwaiter().GetResult() | ConvertFrom-Json
if (!$jobs.ok -or $jobs.data.jobs.Count -ne 1 -or $jobs.data.jobs[0].job_id -cne $jobId) {
    throw 'Command job missing from the unified listing.'
}
$job = Read-ContractReply "/job/$jobId" 200
if ($job.kind -cne 'command' -or $job.state -cne 'done') { throw 'Unexpected command job view.' }
$cancel = Send-Json "/job/$jobId/cancel" '{"client_request_id":"command-cancel-done"}'
if ($cancel.Status -ne 200 -or $cancel.Reply.data.accepted -ne $false -or
    $cancel.Reply.data.outcome -cne 'succeeded') { throw 'Cancelling a finished job changed it.' }
$receipt = Read-ContractReply '/requests?client_request_id=command-smoke' 200
if ($receipt.endpoint -cne '/command' -or $receipt.state -cne 'done') { throw 'Unexpected command receipt.' }
Write-Output 'PASS malformed bodies 400, unknown endpoint 404, command execution with unified job listing and receipt'

$null = Read-ContractReply '/app' 404 '{"target":"missing-fixture","args":null,"cwd":null}'
$null = Read-ContractReply '/app' 501 '{"target":"missing-fixture","elevate":true}'
$null = Read-ContractReply '/app' 400 '{"op":"launch_or_focus","kind":"uri","target":"https://example.invalid/","client_request_id":"bad-focus"}'
$null = Read-ContractReply '/app' 400 '{"op":"force_close","process_id":2147483647,"client_request_id":"bad-force"}'
foreach ($id in 'bad-focus','bad-force') { $null = Read-ContractReply "/requests?client_request_id=$id" 404 }
Write-Output 'PASS missing legacy target 404, elevation 501, invalid combinations 400 without a receipt'

# No real target. HTTP 200 on a repeat acknowledges the lookup, never the operation.
foreach ($case in @(
    @{id='app-smoke'; fields='"op":"launch","kind":"executable","target":"missing-fixture","args":["one","two"]'}
    @{id='focus-smoke'; fields='"op":"launch_or_focus","kind":"aumid","target":"Fixture!Demo"'}
    @{id='force-smoke'; fields='"op":"force_close","process_id":2147483647,"started_at":"2000-01-01T00:00:00.0000000Z"'}
)) {
    $id = $case.id
    $first = '{"client_request_id":"' + $id + '",' + $case.fields + '}'
    $reverse = '{' + $case.fields + ',"client_request_id":"' + $id + '"}'
    $null = Read-ContractReply '/app' 404 $first
    $record = Read-ContractReply "/requests?client_request_id=$id" 200
    $retry = Read-ContractReply '/app' 200 $reverse
    if ($id -eq 'app-smoke') {
        $null = Read-ContractReply '/app' 400 ($first.Replace('["one","two"]','["two","one"]'))
    }
    $after = Read-ContractReply "/requests?client_request_id=$id" 200
    foreach ($item in $record,$retry,$after) {
        if ($item.client_request_id -cne $id -or $item.started_at -cne $record.started_at -or
            $item.state -cne 'failed' -or $item.error_code -cne 'not_found') {
            throw 'The original receipt changed.'
        }
    }
}
Write-Output 'PASS three failed receipts, key-order independent replay, array order conflict and original record retained'

# Real launch and force_close against a copied ping with a unique path.
$pingCopy = "$root\Work-V2\ScreenHarness\AppSmokePing.exe"
Copy-Item -LiteralPath "$env:SystemRoot\System32\PING.EXE" -Destination $pingCopy -Force
$pingJson = $pingCopy.Replace('\','\\')
$launched = Send-Json '/app' ('{"op":"launch","kind":"executable","target":"' + $pingJson +
    '","args":["-n","30","127.0.0.1"],"client_request_id":"app-smoke-ping"}')
if ($launched.Status -ne 200 -or $launched.Reply.data.action -cne 'launch' -or
    $launched.Reply.data.launch_confirmed -ne $true -or $launched.Reply.data.reused -ne $false -or
    !$launched.Reply.data.process_id -or !$launched.Reply.data.started_at) {
    throw 'Executable launch was not confirmed.'
}
$closed = Send-Json '/app' ('{"op":"force_close","process_id":' + $launched.Reply.data.process_id +
    ',"started_at":"' + $launched.Reply.data.started_at + '","client_request_id":"app-smoke-ping-close"}')
if ($closed.Status -ne 200 -or $closed.Reply.data.accepted -ne $true -or
    $closed.Reply.data.exited -ne $true) { throw 'Force close did not confirm exit.' }
Write-Output 'PASS executable launch confirmed and force_close exit confirmed'

if ($health.data.session_state -eq 'ready' -and !(Get-Process charmap -ErrorAction SilentlyContinue)) {
    $charmap = "$env:SystemRoot\System32\charmap.exe".Replace('\','\\')
    $first = Send-Json '/app' ('{"op":"launch_or_focus","kind":"executable","target":"' + $charmap +
        '","client_request_id":"app-smoke-focus-launch"}')
    try {
        if ($first.Status -ne 200 -or $first.Reply.data.action -cne 'launch') {
            throw 'launch_or_focus did not take the launch branch.'
        }
        Start-Sleep -Seconds 2
        $second = Send-Json '/app' ('{"op":"launch_or_focus","kind":"executable","target":"' + $charmap +
            '","client_request_id":"app-smoke-focus"}')
        if ($second.Status -ne 200 -or $second.Reply.data.action -cne 'focus' -or
            $second.Reply.data.focused -ne $true -or
            $second.Reply.data.process_id -ne $first.Reply.data.process_id) {
            throw 'launch_or_focus did not focus the running app.'
        }
    } finally {
        # This shared Windows app may have been opened by the user during the test.
        # The response under test is not independent evidence of ownership.
        Write-Warning 'Character Map may remain open. This test does not close shared desktop applications.'
    }
    Write-Output 'PASS launch_or_focus launch branch then focus branch on the same process'
} else {
    throw 'UNVERIFIED focus branch (desktop not ready or Character Map already open)'
}
