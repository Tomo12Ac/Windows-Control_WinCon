#Requires -Version 7.5
# ScreenHarness simulates the display and input. AppSmoke also operates real programs.
[CmdletBinding()]
param([switch] $InputSmoke, [switch] $AppSmoke, [switch] $FileSmoke, [switch] $SpeedSmoke, [switch] $UiSmoke,
    [switch] $CoordinateSmoke, [switch] $ExpirySmoke, [switch] $SessionLock, [switch] $MixedDpi,
    [switch] $MeasureComparisons)
$ErrorActionPreference = 'Stop'
$tests = @($InputSmoke,$AppSmoke,$FileSmoke,$SpeedSmoke,$UiSmoke,$CoordinateSmoke,$ExpirySmoke,$SessionLock,$MixedDpi,$MeasureComparisons)
if ($tests.Where({ $_.IsPresent }).Count -gt 1) { throw 'Choose one smoke test.' }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = "$root\Work-V2\ScreenHarness\Bin-V2"
function Get-ScreenListener {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object Port -eq 18767
}
if (Get-ScreenListener) { throw '18767 is in use' }
$info = [Diagnostics.ProcessStartInfo]::new("$stage\Bin\WinCon.exe")
$info.WorkingDirectory = "$stage\Bin"
$info.CreateNoWindow = $true
$info.UseShellExecute = $false
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.Environment['TEMP'] = $info.Environment['TMP'] = [IO.Directory]::CreateDirectory("$stage\Work\Temp").FullName
$info.Environment['WINCON_TEST_MIXED_DPI'] = if ($MixedDpi) { '1' } else { '0' }
$mode = '--stage9-test'
$info.ArgumentList.Add($mode)
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
# Boundary tests must receive the host's 10-second timeout before the client aborts.
$http.Timeout = if ($CoordinateSmoke -or $UiSmoke) { [TimeSpan]::FromSeconds(16) } else { [TimeSpan]::FromSeconds(10) }
$server = $null
function Invoke-FixtureReply([hashtable]$request, [int]$status = 200, [string]$route = '', [ref]$bodyBytes) {
    $payload = [Net.Http.StringContent]::new(($request | ConvertTo-Json -Depth 8 -Compress), [Text.Encoding]::UTF8, 'application/json')
    try {
        if (!$route) { $route = $FileSmoke ? '/file' : ($AppSmoke ? '/app' : '/input') }
        $reply = $http.PostAsync($route, $payload).GetAwaiter().GetResult()
        try {
            if ($bodyBytes) { $bodyBytes.Value = $reply.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().Length }
            $body = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            if ([int]$reply.StatusCode -ne $status -or $body.ok -ne ($status -eq 200)) {
                throw "Unexpected response $($reply.StatusCode) for $($request.op) $($body.error.code)"
            }
            return $body
        } finally { $reply.Dispose() }
    } finally { $payload.Dispose() }
}
function Test-ImageReply([string]$query, [string]$mime, [int]$width, [int]$height) {
    $response = $http.GetAsync("/screen?monitor=0$query").GetAwaiter().GetResult()
    try {
        $body = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        if (!$response.IsSuccessStatusCode -or $response.Content.Headers.ContentType.MediaType -ne $mime -or
            !$body.Length -or $response.Content.Headers.ContentLength -ne $body.Length) {
            throw "Unexpected image response $($response.StatusCode) $query"
        }
        foreach ($key in 'Monitor','Width','Height','Captured-At','Layout-Fingerprint','Capture-Id') {
            if (![string]::Join('', $response.Headers.GetValues("X-MuseControl-$key"))) { throw "Missing $key" }
        }
        if ($response.Headers.GetValues('X-MuseControl-Width') -notcontains "$width" -or
            $response.Headers.GetValues('X-MuseControl-Height') -notcontains "$height") { throw 'Unexpected image size' }
        if ($SpeedSmoke) {
            $stream = [IO.MemoryStream]::new($body)
            try {
                $image = [Drawing.Bitmap]::new($stream)
                try {
                    $format = $mime -eq 'image/jpeg' ? [Drawing.Imaging.ImageFormat]::Jpeg : [Drawing.Imaging.ImageFormat]::Png
                    $gold = $image.GetPixel([int]($width / 4), [int]($height / 4))
                    $blue = $image.GetPixel($width - 5, $height - 5)
                    if ($image.RawFormat.Guid -ne $format.Guid -or $image.Width -ne $width -or $image.Height -ne $height -or
                        $gold.R -lt 220 -or $gold.G -lt 175 -or $gold.B -gt 35 -or $blue.B -lt 100 -or $blue.R -gt 35) {
                        throw "Decoded pixels or format differ for $query"
                    }
                } finally { $image.Dispose() }
            } finally { $stream.Dispose() }
        }
        Write-Output "PASS $mime ${width}x${height} $($body.Length) bytes and capture headers"
    } finally { $response.Dispose() }
}
try {
    $server = [Diagnostics.Process]::Start($info)
    $ready = $server.StandardOutput.ReadLineAsync()
    if (!$ready.Wait(15000) -or $ready.Result -ne 'READY') { throw 'ScreenHarness startup failed' }
    $listener = @(Get-ScreenListener)
    if ($listener.Count -ne 1) { throw 'Unexpected 18767 listener' }
    $http.BaseAddress = "http://$($listener[0].Address):18767/"
    $health = $http.GetStringAsync('/health').GetAwaiter().GetResult() | ConvertFrom-Json
    if (!$health.ok -or $health.data.api_version -ne 1 -or $health.data.version -ne '2.0.0') {
        throw 'Unexpected integrated host version.'
    }
    foreach ($capability in 'app','process','screen','input','ui','file','file_transfer','job','requests','system') {
        if ($capability -notin $health.data.capabilities) { throw "Missing $capability" }
    }
    if ($FileSmoke) {
        . "$PSScriptRoot\FileSmoke.ps1"
        return
    }
    if ($AppSmoke) {
        . "$PSScriptRoot\AppSmoke.ps1"
        return
    }
    $layout = $http.GetStringAsync('/screen/monitors').GetAwaiter().GetResult() | ConvertFrom-Json
    if ($MixedDpi) {
        . "$PSScriptRoot\MixedDpi.ps1"
        return
    }
    if ('screen' -notin $health.data.capabilities -or $layout.data.monitors.Count -ne 1 -or
        $layout.data.monitors[0].width -ne 640 -or $layout.data.monitors[0].height -ne 360) {
        throw 'Expected the synthetic display'
    }
    if ($SessionLock) {
        . "$PSScriptRoot\SessionLock.ps1"
        return
    }
    if ($CoordinateSmoke -or $ExpirySmoke) {
        . "$PSScriptRoot\CoordinateSmoke.ps1"
        return
    }
    if ($UiSmoke) {
        . "$PSScriptRoot\UiSmoke.ps1"
        return
    }
    if ($MeasureComparisons) {
        . "$PSScriptRoot\Measure-Comparisons.ps1"
        return
    }
    if ($SpeedSmoke) {
        . "$PSScriptRoot\SpeedSmoke.ps1"
        Test-ImageReply '&format=jpeg' 'image/jpeg' 640 360
        Test-ImageReply '&output_width=320' 'image/png' 320 180
        Test-ImageReply '&x=80&y=60&width=320&height=180' 'image/png' 320 180
    }
    if ($InputSmoke) {
        if ('input' -notin $health.data.capabilities) { throw 'Missing input capability' }
        $cursor = Invoke-FixtureReply @{ op = 'cursor_position' }
        if ($cursor.data.layout_fingerprint -ne $layout.data.layout_fingerprint) { throw 'Missing cursor layout' }
        Write-Output 'PASS cursor_position'
        $v1 = @{ Op='move'; Monitor=0; Width=640; Height=360; X='42'; Y=27
            Layout_Fingerprint=$cursor.data.layout_fingerprint; Client_Request_Id='old-move'; extra='ignored' }
        $null = Invoke-FixtureReply $v1
        $v1.X = 84
        $prior = (Invoke-FixtureReply $v1).data
        $after = (Invoke-FixtureReply @{op='cursor_position'}).data
        if ($prior.state -ne 'done' -or $prior.endpoint -ne '/input' -or $after.x -ne 42 -or $after.y -ne 27) {
            throw 'A V1 input was repeated or the legacy keys were rejected.'
        }
        $null = Invoke-FixtureReply @{op='move_relative'; dx='4'; dy=2; layout_fingerprint=$cursor.data.layout_fingerprint} 400
        Write-Output 'PASS V1 casing, quoted coordinate and extras, single synthetic move despite a changed X, V2 type check'
        $request = @{
            op = 'sequence'; client_request_id = 'smoke'; monitor = 0; width = 640; height = 360
            layout_fingerprint = $cursor.data.layout_fingerprint
            steps = @(@{ op = 'move_relative'; dx = 4; dy = 2 }, @{ op = 'horizontal_scroll'; x = 10; y = 10; delta = 120 })
            post_capture = @{ monitor = 0; output_width = 160; delay_seconds = 0.001 }
        }
        $result = Invoke-FixtureReply $request
        $image = $result.data.post_capture
        if (!$result.data.sent -or $result.data.executed_count -ne 2 -or !$image.ok -or !$image.data.capture_id) {
            throw 'Expected sequence with retained post-capture'
        }
        Write-Output 'PASS sequence, move_relative, horizontal_scroll, post_capture'
        Test-ImageReply "&capture_id=$($image.data.capture_id)" 'image/png' 160 90
        if ((Invoke-FixtureReply $request).data.state -ne 'done') { throw 'Expected completed record' }
        $request.steps[0].dx = 5
        $null = Invoke-FixtureReply $request 400
        Write-Output 'PASS duplicate request record, changed V2 sequence rejected'
        $release = Invoke-FixtureReply @{ op = 'release_all' }
        $badId = Invoke-FixtureReply @{ op = 'release_all'; client_request_id = 'smoke' } 400
        if ($release.data.remaining_count -ne 0 -or $badId.error.code -ne 'invalid_request') { throw 'Unexpected release reply' }
        Write-Output 'PASS release_all idle and ID rejection'
        # One more response pair, using the synthetic sender only.
        $pending = @{
            op = 'move_relative'; dx = 1; dy = 0; layout_fingerprint = $cursor.data.layout_fingerprint
            post_capture = @{ monitor = 0; delay_seconds = 2 }
        }
        $payload = [Net.Http.StringContent]::new(($pending | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
        try {
            $waiting = $http.PostAsync('/input', $payload)
            Start-Sleep -Milliseconds 150
            $interrupt = Invoke-FixtureReply @{ op = 'release_all' }
            $response = $waiting.GetAwaiter().GetResult()
            try {
                $result = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
                if (!$interrupt.data.interrupted -or !$result.ok -or !$result.data.sent -or
                    $result.data.post_capture.ok -ne $false -or $result.data.post_capture.error.code -ne 'busy') {
                    throw 'Expected input success with interrupted capture'
                }
                Write-Output 'PASS release_all during synthetic post-capture delay, sent=true and nested busy'
            } finally { $response.Dispose() }
        } finally { $payload.Dispose() }
        return
    }
    Test-ImageReply '' 'image/png' 640 360
    Test-ImageReply '&unknown=ignored' 'image/png' 640 360
    foreach ($pair in @(@('Monitor=0&extra=ignored',200),@('monitor=0&format=jpeg&extra=bad',400),@('monitor=0&Monitor=0',400))) {
        $response = $http.GetAsync("/screen?$($pair[0])").GetAwaiter().GetResult()
        try { if ([int]$response.StatusCode -ne $pair[1]) { throw "Unexpected screen parameters: $($pair[0])" } }
        finally { $response.Dispose() }
    }
    Write-Output 'PASS V1 full capture with unknown and mixed-case keys, strict V2 capture, duplicate monitor rejected'
    Test-ImageReply '&x=80&y=60&width=320&height=180&output_width=160&format=jpeg&quality=85' 'image/jpeg' 160 90
    $bad = $http.GetAsync('/screen?monitor=0&x=640&y=0&width=1&height=1').GetAwaiter().GetResult()
    try {
        $result = $bad.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ([int]$bad.StatusCode -ne 400 -or $result.error.code -ne 'invalid_request') { throw 'Expected invalid_request' }
        Write-Output 'PASS invalid_request outside monitor'
    } finally { $bad.Dispose() }
} finally {
    $http.Dispose()
    if ($server) {
        try {
            $server.StandardInput.Close()
            if (!$server.WaitForExit(15000) -or $server.ExitCode -ne 0) { throw 'ScreenHarness shutdown failed' }
        } finally { $server.Dispose() }
        if (Get-ScreenListener) { throw '18767 was not released' }
    }
}
