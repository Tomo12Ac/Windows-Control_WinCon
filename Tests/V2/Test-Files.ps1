#Requires -Version 7.5
# Use a private copy of ScreenHarness, or the development host for the opt-in cross-volume check.
[CmdletBinding()]
param(
    [ValidateSet('Files','FileContracts','Jobs','HashChange','Archives','ArchiveFolders','Limits','All','Timing','TransferTiming','Lifecycle','Capacity','Retention','Rebind','Recycle','RecycleFolder','Access','CrossVolume')] [string] $Suite = 'All',
    [switch] $WithCapture
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Stage9Health.ps1"
if ($WithCapture -and $Suite -ne 'Rebind') { throw '-WithCapture requires -Suite Rebind.' }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$harness = Join-Path $root 'Work-V2\ScreenHarness\Bin-V2'
if ($Suite -eq 'CrossVolume') { $harness = Join-Path $root 'Bin-V2' }
$parent = [IO.Directory]::CreateDirectory("$root\Work-V2\FileChecks")
$runName = [guid]::NewGuid().ToString('N')
$runRoot = Join-Path $parent.FullName $runName
$stage = Join-Path $runRoot 'Bin-V2'
$base = Join-Path $stage 'Work\Stage7Fixture'
$server = $null
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(15)
function Get-FileListener {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object Port -eq 18767
}
function Start-FileHost([hashtable]$Options = @{}, [switch]$CheckArchiveObserver) {
    if (Get-FileListener) { throw '18767 is in use.' }
    $config = Get-Content -LiteralPath "$harness\Config\WinCon.V2.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($key in $Options.Keys) { $config[$key] = $Options[$key] }
    [IO.File]::WriteAllText("$stage\Config\WinCon.V2.json", ($config | ConvertTo-Json -Depth 8))
    $info = [Diagnostics.ProcessStartInfo]::new("$stage\Bin\WinCon.exe")
    $info.WorkingDirectory = "$stage\Bin"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.Environment['TEMP'] = $info.Environment['TMP'] = [IO.Directory]::CreateDirectory("$stage\Work\Temp").FullName
    $info.Environment['WINCON_TEST_ARCHIVE_OBSERVER'] = $CheckArchiveObserver ? '1' : '0'
    $mode = switch ($Suite) { 'Rebind' { '--stage9-rebind' } 'CrossVolume' { '--stage9' } default { '--stage9-test' } }
    $info.ArgumentList.Add($mode)
    $script:server = [Diagnostics.Process]::Start($info)
    $ready = $server.StandardOutput.ReadLineAsync()
    if (!$ready.Wait(15000) -or $ready.Result -ne 'READY') { throw 'Stage 9 fixture failed to start.' }
    $listener = @(Get-FileListener)
    if ($listener.Count -ne 1 -or $server.HasExited -or $server.MainModule.FileName -ne $info.FileName) {
        throw 'Unexpected file fixture process or listener.'
    }
    $script:origin = "http://$($listener[0].Address):18767"
    $health = Get-FileReply '/health'
    if (!(Test-Stage9Health $health.data @('file','file_transfer','job','system','requests'))) {
        throw 'Unexpected file fixture version or capabilities.'
    }
    if ($Suite -eq 'Rebind') {
        $script:beforeHealth = $health.data
        Write-Output "Rebind fixture session=$($health.data.session_state)"
    }
}
function Stop-FileHost {
    if ($server) {
        if (!$server.HasExited) { $server.StandardInput.Close() }
        if (!$server.WaitForExit(15000)) { throw 'File fixture did not exit.' }
        if ($Suite -in 'Recycle','RecycleFolder') { $server.StandardOutput.ReadToEnd().Trim() }
        $exitCode = $server.ExitCode
        $server.Dispose()
        $script:server = $null
        if ($exitCode -ne 0 -or (Get-FileListener)) { throw "Unexpected fixture shutdown ($exitCode)." }
    }
}
function Read-FileReply($Reply, [int]$Status, [string]$Label) {
    try {
        $body = $Reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json -Depth 24
        $codes = @{400='invalid_request';403='forbidden';404='not_found';409='busy';423='locked';
            500='internal';501='not_supported';504='timeout'}
        if ([int]$Reply.StatusCode -ne $Status -or $body.ok -isnot [bool] -or $body.ok -ne ($Status -eq 200) -or
            ($Status -ne 200 -and (!$codes.ContainsKey($Status) -or $body.error.code -cne $codes[$Status]))) {
            throw "$Label expected $Status, got $([int]$Reply.StatusCode) $($body.error.code) $($body.error.message)"
        }
        return $body
    } finally { $Reply.Dispose() }
}
function Send-FileBytes([string]$Path, [byte[]]$Bytes, [string]$Id = '', [int]$Status = 200,
    [string]$Mime = 'application/octet-stream') {
    $url = "$origin/file/upload?path=$([Uri]::EscapeDataString($Path))"
    if ($Id) { $url += "&client_request_id=$Id" }
    $data = [Net.Http.ByteArrayContent]::new($Bytes)
    $data.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new($Mime)
    try {
        Read-FileReply ($http.PostAsync($url, $data).GetAwaiter().GetResult()) $Status 'upload'
    } finally { $data.Dispose() }
}
function Get-FileReply([string]$Route, [int]$Status = 200) {
    Read-FileReply ($http.GetAsync("$origin$Route").GetAwaiter().GetResult()) $Status ($Route.Split('?')[0])
}
function Invoke-FileCheck([hashtable]$Request, [int]$Status = 200, [string]$Route = '/file') {
    $content = [Net.Http.StringContent]::new(($Request | ConvertTo-Json -Depth 12 -Compress), [Text.Encoding]::UTF8, 'application/json')
    try {
        Read-FileReply ($http.PostAsync("$origin$Route", $content).GetAwaiter().GetResult()) $Status "$Route $($Request.op)"
    } finally { $content.Dispose() }
}
function Start-FileJob([hashtable]$Request) {
    $data = (Invoke-FileCheck $Request).data
    if ($data.accepted -ne $true -or ![guid]::TryParseExact($data.job_id,'D',[ref]([guid]::Empty)) -or
        $data.client_request_id -ne $Request.client_request_id) { throw "Invalid job receipt for $($Request.op)" }
    return $data.job_id
}
function Wait-FileJob([string]$JobId, [string]$Outcome = 'succeeded') {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $job = (Get-FileReply "/job/$JobId").data
        if ($job.kind -ne 'file' -or $job.job_id -ne $JobId) { throw 'Unrelated job.' }
        if ($job.state -eq 'done') {
            if ($job.outcome -ne $Outcome -or !$job.finished_at -or $job.result.cleanup_incomplete -or $job.data.cleanup_incomplete) {
                throw "$($job.op) expected $Outcome, got $($job.outcome) $($job.error.code) $($job.error.message)"
            }
            return $job
        }
        if ($job.state -ne 'running' -or $job.outcome) { throw 'Invalid pending job.' }
        Start-Sleep -Milliseconds 40
    } while ($watch.Elapsed.TotalSeconds -lt 30)
    throw 'File job still running after 30 seconds.'
}
function Get-FileDigest([byte[]]$Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant()
}
function Assert-FileContent([string]$Path, [byte[]]$Bytes) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf) -or
        (Get-FileDigest ([IO.File]::ReadAllBytes($Path))) -cne (Get-FileDigest $Bytes)) { throw "Content differs: $Path" }
}
if (Get-FileListener) { throw '18767 is in use.' }
foreach ($dir in "$root\Work-V2",$parent.FullName,$harness,"$harness\Bin","$harness\Config") {
    if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked folder: $dir" }
}
if (Test-Path -LiteralPath $runRoot) { throw 'File fixture already exists.' }
[void][IO.Directory]::CreateDirectory($runRoot)
try {
    [void][IO.Directory]::CreateDirectory($base)
    [void][IO.Directory]::CreateDirectory("$stage\Config")
    Copy-Item -LiteralPath "$harness\Bin" -Destination "$stage\Bin" -Recurse
    $settings = Get-Content -LiteralPath "$harness\Config\WinCon.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($Suite -eq 'Capacity') { $settings.request_count_limit = 1 }
    if ($Suite -eq 'Retention') {
        $settings.job_count_limit = 2
        $settings.job_retention_seconds = 2
        $settings.request_retention_seconds = 5
        $settings.job_max_runtime_seconds = 1
        $settings.command_timeout_seconds = 1 # The common configuration requires this to fit the job limit.
    }
    $settings.excluded_paths += 'Work\Stage7Fixture\branch\excluded'
    if ($Suite -in 'ArchiveFolders','Archives','All') {
        $settings.excluded_paths += 'Work\Stage7Fixture\archive-folders\組\空 欄\skip'
    }
    if ($Suite -in 'FileContracts','Files','All') {
        $settings.excluded_paths += @('Work\Stage7Fixture\contracts\filtered\skip\nested',
            'Work\Stage7Fixture\contracts\filtered\skip', 'Work\Stage7Fixture\contracts\out\skip',
            'Work\Stage7Fixture\contracts\copy\skip', 'Work\Stage7Fixture\contracts\copy\skip\nested',
            'Work\Stage7Fixture\contracts\copy\folder\omit.txt')
    }
    if ($Suite -in 'Files','FileContracts','All') { $settings.excluded_paths += 'Work\Stage7Fixture\list-alias\masked' }
    [IO.File]::WriteAllText("$stage\Config\WinCon.json", ($settings | ConvertTo-Json -Depth 8))
    if ($Suite -eq 'Capacity') {
        Start-FileHost @{max_concurrent_requests=2}
        . "$PSScriptRoot\Capacity.ps1"
        return
    }
    if ($Suite -eq 'Retention') {
        Start-FileHost @{search_timeout_seconds=30}
        . "$PSScriptRoot\Retention.ps1"
        return
    }
    Start-FileHost -CheckArchiveObserver:($Suite -in 'Lifecycle','ArchiveFolders','Archives','All')
    if ($Suite -eq 'Rebind') {
        $before = $server.Id
        $sample = "$base\rebind.txt"
        $request = @{op='write';path=$sample;text='before';client_request_id='rebind'}
        $null = Invoke-FileCheck $request
        if ($WithCapture) {
            # The rebind-only mode is available solely in ScreenHarness, with its synthetic input device.
            $layout = (Get-FileReply '/screen/monitors').data
            if ($layout.monitors.Count -ne 1 -or $layout.monitors[0].width -ne 640 -or
                $layout.monitors[0].height -ne 360) { throw 'Expected the synthetic desktop.' }
            $move = @{op='move';monitor=0;width=640;height=360;x=3;y=4;layout_fingerprint=$layout.layout_fingerprint}
            $age = [Diagnostics.Stopwatch]::StartNew()
            $capture = (Invoke-FileCheck ($move + @{post_capture=@{monitor=0;output_width=160}}) 200 '/input').data.post_capture.data
            if (!$capture.capture_id -or $capture.width -ne 160 -or $capture.height -ne 90) { throw 'Missing synthetic frame.' }
            $screenUrl = "/screen?monitor=0&capture_id=$($capture.capture_id)"
            $imageHash = Get-FileDigest ($http.GetByteArrayAsync("$origin$screenUrl").GetAwaiter().GetResult())
            $imageMove = @{op='move';x=10;y=12;monitor=0;width=160;height=90;capture_id=$capture.capture_id
                layout_fingerprint=$layout.layout_fingerprint}
        }
        $server.StandardInput.WriteLine('detach')
        $message = $server.StandardOutput.ReadLineAsync()
        if (!$message.Wait(10000) -or $message.Result -ne 'DETACHED' -or (Get-FileListener)) {
            throw 'Listener did not detach.'
        }
        $server.StandardInput.WriteLine('restore')
        $message = $server.StandardOutput.ReadLineAsync()
        if (!$message.Wait(15000) -or $message.Result -ne 'READY' -or $server.HasExited -or $server.Id -ne $before) {
            throw 'Listener did not return in the original process.'
        }
        $request.text = 'after'
        if ((Get-FileReply '/requests?client_request_id=rebind').data.state -ne 'done' -or
            (Invoke-FileCheck $request).data.state -ne 'done' -or [IO.File]::ReadAllText($sample) -cne 'before') {
            throw 'The restored listener lost or repeated a request.'
        }
        $afterHealth = (Get-FileReply '/health').data
        if (!(Test-Stage9Health $afterHealth @('file','file_transfer','job','system','requests') $beforeHealth)) {
            throw 'Listener version or capabilities changed after rebinding.'
        }
        Write-Output "PASS test listener restored in PID $before with history, content, version and capabilities retained"
        if (!$WithCapture) { return }
        if ((Get-FileDigest ($http.GetByteArrayAsync("$origin$screenUrl").GetAwaiter().GetResult())) -cne $imageHash) {
            throw 'Rebinding changed the retained bytes.'
        }
        $null = Invoke-FileCheck $imageMove 200 '/input'
        $point = (Invoke-FileCheck @{op='cursor_position'} 200 '/input').data
        if ($point.x -ne 42 -or $point.y -ne 50) { throw 'Rebinding changed the coordinate mapping.' }
        Stop-FileHost
        Start-FileHost
        if ((Get-FileReply '/screen/monitors').data.layout_fingerprint -ne $layout.layout_fingerprint) {
            throw 'Unexpected layout change after fixture restart.'
        }
        $null = Get-FileReply $screenUrl 400
        $startPoint = (Invoke-FileCheck @{op='cursor_position'} 200 '/input').data
        $null = Invoke-FileCheck $imageMove 400 '/input'
        $endPoint = (Invoke-FileCheck @{op='cursor_position'} 200 '/input').data
        if ($age.Elapsed.TotalSeconds -ge 60 -or $startPoint.x -ne $endPoint.x -or $startPoint.y -ne $endPoint.y) {
            throw 'Stale frame test exceeded its lifetime or moved the synthetic cursor.'
        }
        $null = Invoke-FileCheck $move 200 '/input'
        Write-Output 'PASS rebind retains image bytes and mapping, process restart rejects both before natural expiry'
    }
    if ($Suite -in 'Timing','TransferTiming') { . "$PSScriptRoot\Measure-Files.ps1" }
    if ($Suite -in 'Files','FileContracts','All') {
        . "$PSScriptRoot\FileIntegration.ps1"
        & "$PSScriptRoot\FileContracts.ps1"
    }
    if ($Suite -in 'Jobs','All') { . "$PSScriptRoot\FileJobIntegration.ps1" }
    if ($Suite -in 'HashChange','All') { & "$PSScriptRoot\HashChange.ps1" }
    if ($Suite -in 'Archives','All') { . "$PSScriptRoot\ArchiveIntegration.ps1" }
    if ($Suite -in 'ArchiveFolders','Archives','All') { & "$PSScriptRoot\ArchiveFolders.ps1" }
    if ($Suite -in 'Limits','All') { . "$PSScriptRoot\ArchiveLimits.ps1" }
    if ($Suite -eq 'Lifecycle') { . "$PSScriptRoot\Lifecycle.ps1" }
    if ($Suite -in 'Access','CrossVolume') { & "$PSScriptRoot\FileDevices.ps1" }
    if ($Suite -in 'Recycle','RecycleFolder') {
        $testName = "WinCon-Recycle-$runName"
        if ($Suite -eq 'Recycle') { $testName += '.txt' }
        $sample = "$base\$testName"
        $contents = [Text.Encoding]::UTF8.GetBytes('WinCon recycle test')
        if ($Suite -eq 'RecycleFolder') {
            $null = New-Item -ItemType Directory -Path $sample -ErrorAction Stop
            [IO.File]::WriteAllBytes("$sample\sample.txt",$contents)
        } else { [IO.File]::WriteAllBytes($sample,$contents) }
        Write-Output "Recycle fixture: $testName"
        $request = @{op='recycle';path=$sample;client_request_id=$runName}
        $requestFailure = $null
        try { $result = (Invoke-FileCheck $request).data }
        catch { $requestFailure = $_ }
        $sourcePresent = Test-Path -LiteralPath $sample
        $receipt = (Get-FileReply "/requests?client_request_id=$runName").data
        Write-Output "Recycle record=$($receipt.state) error=$($receipt.error_code) sourcePresent=$sourcePresent"
        $shell = New-Object -ComObject Shell.Application
        try {
            $bin = $shell.NameSpace(10)
            $found = @($bin.Items() | Where-Object { $_.ExtendedProperty('System.FileName') -eq $testName -or
                $_.Name -eq $testName -or $_.Name -eq [IO.Path]::GetFileNameWithoutExtension($testName) })
            if ($found.Count -ne 1) { throw "Check recycle bin for $testName." }
            if ($Suite -eq 'RecycleFolder') {
                $moved = $found[0].Path
                if (!$found[0].IsFolder -or ![IO.Directory]::Exists($moved) -or
                    [IO.Directory]::GetFileSystemEntries($moved).Length -ne 1) { throw 'Missing recycled folder or unexpected children.' }
                Assert-FileContent "$moved\sample.txt" $contents
            } elseif ($found[0].Size -ne 19) { throw 'Wrong recycled file size.' }
            Write-Output "Verified one 19-byte fixture in the recycle bin: $testName"
            if ($requestFailure) { throw $requestFailure }
            if (!$result.recycled -or $result.path -ne $sample -or $sourcePresent) { throw 'Recycle failed.' }
            if ($receipt.state -ne 'done' -or (Invoke-FileCheck $request).data.state -ne 'done') { throw 'Recycle receipt missing.' }
            Write-Output "PASS recycle and replay. Left one 19-byte fixture in the recycle bin: $testName"
        } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
    }
} finally {
    $http.Dispose()
    Stop-FileHost
    $actual = (Resolve-Path -LiteralPath $runRoot).ProviderPath
    if ($actual -ne $runRoot -or [IO.Path]::GetDirectoryName($actual) -ne $parent.FullName -or
        [IO.Path]::GetFileName($actual) -cne $runName -or
        ((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $actual -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Unexpected file fixture path, left in place: $actual"
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
    if (Test-Path -LiteralPath $actual) { throw 'Fixture cleanup incomplete.' }
}
