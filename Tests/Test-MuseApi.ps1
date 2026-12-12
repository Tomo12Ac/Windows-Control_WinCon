#Requires -Version 7.0
# 前提: 全機能を有効にした WinCon V1 が稼働中で、BaseUri に接続できること。
# 検査中はロック状態を維持する。Work 直下に一時フォルダを作り、終了時に削除する。
# コマンド実行、アプリ起動、画面取得、実入力、停止・再起動は行わない。
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [uri] $BaseUri
)

$ErrorActionPreference = 'Stop'
if (-not $BaseUri.IsAbsoluteUri -or $BaseUri.Scheme -ne 'http' -or $BaseUri.AbsolutePath -ne '/' -or
    $BaseUri.Query -or $BaseUri.Fragment -or $BaseUri.UserInfo) {
    throw 'Use the WinCon base address with no path, query, fragment or credentials.'
}

$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.BaseAddress = $BaseUri
$http.Timeout = [TimeSpan]::FromSeconds(20)
$fixture = 'wincon-acceptance-' + [Guid]::NewGuid().ToString('N')

function Send-WinConRequest {
    param([string] $Method, [string] $Path, [object] $Body, [string] $Code,
        [string] $HostOverride, [string] $Origin, [string] $ContentType = 'application/json')

    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Path)
    try {
        if ($HostOverride) { $request.Headers.Host = $HostOverride }
        if ($Origin) { $request.Headers.Add('Origin', $Origin) }
        if ($null -ne $Body) {
            $request.Content = [Net.Http.StringContent]::new(
                ($Body | ConvertTo-Json -Depth 12 -Compress), [Text.Encoding]::UTF8, $ContentType)
        }
        $response = $http.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ($response.Headers.Contains('Access-Control-Allow-Origin')) { throw 'WinCon enabled CORS.' }
            $reply = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            $status = [int] $response.StatusCode
            if ($Code) {
                $expectedStatus = @{ invalid_request = 400; forbidden = 403; not_found = 404; locked = 423 }
                if ($status -ne $expectedStatus[$Code] -or $reply.ok -isnot [bool] -or $reply.ok -or
                    $reply.error.code -cne $Code -or $reply.error.retryable -isnot [bool] -or
                    [string]::IsNullOrWhiteSpace($reply.error.message)) {
                    throw "Expected $Code at $Path, got HTTP $status ($($reply.error.code))."
                }
                return
            } elseif ($status -ne 200 -or $reply.ok -isnot [bool] -or -not $reply.ok -or $null -eq $reply.data) {
                throw "Expected success at $Path, got HTTP $status ($($reply.error.code))."
            }
            return $reply.data
        } finally {
            $response.Dispose()
        }
    } finally {
        $request.Dispose()
    }
}

$cleanupPath = $null
try {
    $health = Send-WinConRequest -Method GET -Path '/health'
    $required = @('health', 'command', 'job', 'requests', 'file', 'file_transfer', 'screen', 'ui', 'input', 'app', 'system')
    $missing = @($required | Where-Object { $_ -cnotin $health.capabilities })
    if ($health.platform -ne 'windows' -or $health.api_version -ne 1 -or
        $health.session_state -notin @('ready', 'locked', 'disconnected') -or
        $health.capabilities -isnot [array] -or $missing.Count) {
        throw "Unexpected platform, API version, state or capabilities. Missing: $($missing -join ', ')"
    }
    Send-WinConRequest -Method GET -Path '/health' -HostOverride 'wincon-probe.invalid' -Code 'forbidden'
    Send-WinConRequest -Method GET -Path '/health' -Origin 'https://wincon-probe.invalid' -Code 'forbidden'
    Send-WinConRequest -Method POST -Path '/command' -Body @{} -ContentType 'text/plain' -Code 'invalid_request'
    Write-Output 'PASS /health, all 11 capabilities, Host, Origin and Content-Type checks.'

    Send-WinConRequest -Method POST -Path '/command' -Body @{} -Code 'invalid_request'
    Send-WinConRequest -Method POST -Path '/app' -Body @{} -Code 'invalid_request'
    Send-WinConRequest -Method POST -Path '/system' -Body @{} -Code 'invalid_request'
    # Filter by a fresh ID so existing jobs and their output are never requested.
    $list = Send-WinConRequest -Method GET -Path "/job?client_request_id=$fixture"
    if ($list.jobs -isnot [array] -or $list.jobs.Count -ne 0) {
        throw 'Expected an empty jobs array for a new request ID.'
    }
    Send-WinConRequest -Method GET -Path "/job/$([guid]::NewGuid())" -Code 'not_found'
    Send-WinConRequest -Method GET -Path '/requests' -Code 'invalid_request'
    Send-WinConRequest -Method GET -Path "/requests?client_request_id=$fixture" -Code 'not_found'
    Write-Output 'PASS /command, /app and /system validation, /job listing and missing job/request.'

    $desktopCode = 'locked'
    if ($health.session_state -eq 'ready') {
        $desktopCode = 'invalid_request'
        $layout = Send-WinConRequest -Method GET -Path '/screen/monitors'
        if ([string]::IsNullOrWhiteSpace($layout.layout_fingerprint) -or
            $layout.monitors -isnot [array] -or $layout.monitors.Count -eq 0 -or
            @($layout.monitors | Where-Object { $_.width -le 0 -or $_.height -le 0 }).Count) {
            throw 'Expected a layout fingerprint and positive monitor dimensions.'
        }
    } else {
        Send-WinConRequest -Method GET -Path '/screen/monitors' -Code 'locked'
    }
    Send-WinConRequest -Method GET -Path '/screen?monitor=invalid' -Code $desktopCode
    Send-WinConRequest -Method POST -Path '/ui' -Body @{} -Code $desktopCode
    Send-WinConRequest -Method POST -Path '/input' -Body @{} -Code $desktopCode
    Write-Output "PASS /screen/monitors, /screen, /ui and /input ($($health.session_state), $desktopCode)."

    $root = Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'info'; path = '.' }
    Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'info'; path = $fixture } -Code 'not_found'
    $created = Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'mkdir'; path = $fixture }
    $expected = $root.path.TrimEnd('\') + '\' + $fixture
    if ($created.path -ne $expected) { throw 'The acceptance fixture was not created directly under the server work folder.' }
    $cleanupPath = $created.path

    $textPath = $fixture + '\日本語.txt'
    $sample = 'MuseControl 検証用'
    $write = @{
        op = 'write'; path = $textPath; text = $sample; append = $true; client_request_id = $fixture
    }
    $null = Send-WinConRequest -Method POST -Path '/file' -Body $write
    $record = Send-WinConRequest -Method GET -Path "/requests?client_request_id=$fixture"
    if ($record.client_request_id -cne $fixture -or $record.endpoint -ne '/file' -or $record.state -ne 'done') {
        throw 'The file request record was not available.'
    }
    $duplicate = Send-WinConRequest -Method POST -Path '/file' -Body $write
    if ($duplicate.client_request_id -cne $fixture -or $duplicate.state -ne 'done') {
        throw 'Repeated append did not return the existing request record.'
    }
    $read = Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'read'; path = $textPath }
    if ($read.text -cne $sample) { throw 'The UTF-8 text round trip failed.' }
    $filePath = $fixture + '\binary.bin'
    $source = [byte[]] (0, 1, 2, 128, 255)
    $encoded = [uri]::EscapeDataString($filePath)
    $content = [Net.Http.ByteArrayContent]::new($source)
    try {
        $content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/octet-stream')
        $upload = $http.PostAsync("/file/upload?path=$encoded", $content).GetAwaiter().GetResult()
        try {
            $reply = $upload.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            if (-not $upload.IsSuccessStatusCode -or -not $reply.ok -or $reply.data.bytes_written -ne $source.Length) {
                throw 'Binary upload failed.'
            }
        } finally {
            $upload.Dispose()
        }
    } finally {
        $content.Dispose()
    }
    $download = $http.GetAsync("/file/download?path=$encoded").GetAwaiter().GetResult()
    try {
        $bytes = $download.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        if (-not $download.IsSuccessStatusCode -or $download.Content.Headers.ContentLength -ne $source.Length -or
            [Convert]::ToBase64String($bytes) -cne [Convert]::ToBase64String($source)) {
            throw 'Binary download bytes or length differed.'
        }
    } finally {
        $download.Dispose()
    }
    Write-Output 'PASS /requests, duplicate prevention, /file Japanese name, UTF-8 text and binary transfer.'
} finally {
    try {
        if ($cleanupPath) {
            $null = Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'delete'; path = $cleanupPath; recursive = $true }
            Send-WinConRequest -Method POST -Path '/file' -Body @{ op = 'info'; path = $fixture } -Code 'not_found'
            Write-Output 'PASS fixture cleanup.'
        }
    } finally {
        $http.Dispose()
    }
}
