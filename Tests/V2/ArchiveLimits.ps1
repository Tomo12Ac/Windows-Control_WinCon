# Special settings live in this disposable copy only. Run via Test-Files.ps1.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite Limits'
}
$limits = [IO.Directory]::CreateDirectory("$base\limits").FullName
$bytes = [byte[]](0..255)
$src = "$limits\payload.bin"
[IO.File]::WriteAllBytes($src,$bytes)
$zip = "$limits\limit.zip"
$create = @{op='compress';path=$src;format='zip';destination=$zip}
$null = Wait-FileJob (Start-FileJob $create)
$extract = @{op='extract';path=$zip;destination="$limits\restored"}
Stop-FileHost
Start-FileHost @{extract_max_bytes=255}
$blocked = Wait-FileJob (Start-FileJob $extract) 'failed'
if ($blocked.error.code -ne 'forbidden' -or $blocked.data.files_processed -ne 0 -or (Test-Path $extract.destination)) {
    throw 'Extraction crossed the configured limit or left output.'
}
Stop-FileHost
Start-FileHost @{extract_max_bytes=256}
$allowed = Wait-FileJob (Start-FileJob $extract)
if ($allowed.result.bytes_processed -ne 256) { throw 'Exact size rejected.' }
Assert-FileContent "$limits\restored\payload.bin" $bytes
Write-Output 'PASS extracted size at limit, excess byte refused before output'

# Rejection of a missing or obsolete version is checked before any program can be started.
$tool = "$limits\7z.exe"
$initial = @{op='compress';path=$src;destination="$limits\unused.7z";format='7z'}
foreach ($case in 'missing','old') {
    Stop-FileHost
    if ($case -eq 'old') {
        # Check PE metadata only. This simulates a numerically old version, not an old 7-Zip install.
        Copy-Item -LiteralPath "$stage\Bin\WinCon.dll" -Destination $tool
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($tool)
        if ($version.FileMajorPart -notin (1..14)) { throw 'This fixture cannot represent an old version.' }
    }
    Start-FileHost @{seven_zip_path=$tool}
    $failure = Invoke-FileCheck $initial 501
    $expected = if ($case -eq 'old') { '{0}.{1:00}' -f $version.FileMajorPart,$version.FileMinorPart } else { $null }
    if ($failure.error.code -ne 'not_supported' -or $failure.data.required_version -ne '15.12' -or
        $failure.data.detected_version -ne $expected -or (Test-Path $initial.destination) -or
        (Get-FileReply '/job').data.jobs.Count -or (Invoke-FileCheck @{op='hash';path=$src}).data.hash -cne (Get-FileDigest $bytes)) {
        throw "Unexpected $case archive-tool handling."
    }
    Write-Output "PASS configured $case tool (version fixture), no job or output, regular operations available"
}
Stop-FileHost
Start-FileHost

# Protected descendants and junctions are skipped; even skip mode must retain originals.
$branch = [IO.Directory]::CreateDirectory("$base\branch").FullName
$excluded = [IO.Directory]::CreateDirectory("$branch\excluded").FullName
$included = [IO.Directory]::CreateDirectory("$branch\visible").FullName
[IO.File]::WriteAllBytes("$excluded\omit.bin",$bytes)
[IO.File]::WriteAllBytes("$included\keep.bin",$bytes)
$junction = "$branch\alias"
$null = New-Item -ItemType Junction -Path $junction -Target $included
try {
    $partialZip = "$limits\partial.7z"
    $partial = (Wait-FileJob (Start-FileJob @{op='compress';path=$branch;destination=$partialZip;format='7z';
        delete_source=$true;delete_verification='skip'})).result
    if (!$partial.partial -or $partial.skipped.links -ne 1 -or $partial.skipped.excluded -ne 1 -or
        $partial.source_deleted -ne $false -or $partial.delete_reason -ne 'skipped_entries' -or $partial.deleted_count -ne 0) {
        throw 'Skipped sources not preserved.'
    }
    Assert-FileContent "$excluded\omit.bin" $bytes
    Assert-FileContent "$included\keep.bin" $bytes
    $null = Wait-FileJob (Start-FileJob @{op='extract';path=$partialZip;destination="$limits\copy"})
    if ((Test-Path "$limits\copy\branch\excluded") -or (Test-Path "$limits\copy\branch\alias")) { throw 'Unexpected archive member.' }
    Assert-FileContent "$limits\copy\branch\visible\keep.bin" $bytes
} finally {
    $item = Get-Item -LiteralPath $junction -Force
    if ($item.LinkType -ne 'Junction' -or $item.LinkTarget -ne $included) { throw 'Unexpected junction.' }
    [IO.Directory]::Delete($junction,$false)
}
Write-Output 'PASS excluded and linked descendants omitted from archive, original tree kept even in skip mode'

# A reader denying delete access must keep the whole set, even when a previous member already matched.
$retained = [IO.Directory]::CreateDirectory("$limits\retained").FullName
$first = "$retained\a.bin"
$last = "$retained\b.bin"
[IO.File]::WriteAllBytes($first,$bytes)
[IO.File]::WriteAllBytes($last,$bytes)
$locked = [IO.File]::OpenRead($last)
try {
    $protected = (Wait-FileJob (Start-FileJob @{op='compress';path=$retained;format='7z';destination="$limits\locked.7z";
        delete_source=$true;delete_verification='full'})).result
    if ($protected.source_deleted -ne $false -or $protected.deleted_count -ne 0 -or $protected.retained_count -ne 3 -or
        $protected.delete_reason -ne 'verification_unavailable_or_changed') { throw 'Delete contention was not reported.' }
} finally { $locked.Dispose() }
Assert-FileContent $first $bytes
Assert-FileContent $last $bytes
$updated = (Wait-FileJob (Start-FileJob @{op='compress';path=$retained;format='7z';destination="$limits\locked.7z";
    conflict='update';delete_source=$true;delete_verification='skip'})).result
if ($updated.updated_skipped -ne 2 -or !$updated.partial -or $updated.source_deleted -ne $false -or
    $updated.delete_reason -ne 'skipped_entries' -or $updated.deleted_count -ne 0) { throw 'Unmodified entries lost after update.' }
Assert-FileContent $first $bytes
Assert-FileContent $last $bytes
Write-Output 'PASS source lock and unchanged archive update retain every original'

# A write in progress conflicts with a stable hash. After release, a new hash must include the change.
$writer = [IO.File]::Open($last,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::Read)
try {
    $writer.WriteByte(42)
    $writer.Flush()
    $conflict = Invoke-FileCheck @{op='hash';path=$last} 409
    if (!$conflict.error.retryable -or $conflict.data.hash) { throw 'Hash of a changing file was returned.' }
} finally { $writer.Dispose() }
$newBytes = $bytes.Clone()
$newBytes[0] = 42
if ((Invoke-FileCheck @{op='hash';path=$last}).data.hash -cne (Get-FileDigest $newBytes)) { throw 'Hash recovery mismatch.' }
Write-Output 'PASS busy while a writer owns the file, updated hash after release'

# Use a per-run throwaway string only. Do not print it or pass it through the test runner command line.
$testValue = [guid]::NewGuid().ToString('N')
foreach ($kind in '7z','zip') {
    $archive = "$limits\encrypted.$kind"
    $request = @{op='compress';path=$src;destination=$archive;format=$kind;password=$testValue;encryption='aes256';
        archive_test=$true;encrypt_names=($kind -eq '7z');client_request_id="encrypted-$kind"}
    $job = Wait-FileJob (Start-FileJob $request)
    $destination = "$limits\decrypt-$kind"
    $restored = Wait-FileJob (Start-FileJob @{op='extract';path=$archive;destination=$destination;password=$testValue})
    Assert-FileContent "$destination\payload.bin" $bytes
    $wrong = Wait-FileJob (Start-FileJob @{op='extract';path=$archive;destination="$limits\wrong-$kind";password='wrong'}) 'failed'
    if ($wrong.error.code -ne 'invalid_request' -or (Test-Path -LiteralPath "$limits\wrong-$kind")) {
        throw 'Wrong password produced output or an unexpected error.'
    }
    $other = Get-FileReply "/requests?client_request_id=encrypted-$kind"
    $views = @($job,$restored,$other,(Get-FileReply '/job')) | ConvertTo-Json -Depth 16
    if ($views.Contains($testValue)) { throw 'Test string in API result.' }
}
Stop-FileHost
$observed = @(Get-ChildItem -LiteralPath "$stage\Logs","$stage\Config","$stage\Work\Temp" -File -Recurse -Force)
if (!$observed.Count -or !($observed | Where-Object Extension -eq '.jsonl')) { throw 'Missing fixture logs.' }
foreach ($file in $observed) {
    if (Select-String -LiteralPath $file.FullName -Quiet -SimpleMatch $testValue) {
        throw "Test string found in $($file.Name)."
    }
}
$testValue = $null
Start-FileHost
Write-Output 'PASS disposable AES256 7z/zip round trips, no test string in observed API, logs, settings or remaining scratch'

# Mutation after the enumeration step: one incompressible original keeps the job observable.
$sourceDir = [IO.Directory]::CreateDirectory("$limits\change").FullName
$random = [byte[]]::new(3MB)
[Random]::new(940).NextBytes($random)
[IO.File]::WriteAllBytes("$sourceDir\payload.bin",$random)
$change = @{op='compress';path=$sourceDir;format='7z';method='lzma2';level=5;threads=1;dictionary_bytes=1MB;
    delete_source=$true;delete_verification='full'}
function Wait-ArchiveCreation([string]$Id) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $state = (Get-FileReply "/job/$Id").data
        if ($state.state -ne 'running' -or $state.progress_percent -gt 15) { throw 'Archive finished before observation.' }
        if ($state.progress_percent -eq 15) { return }
        Start-Sleep -Milliseconds 10
    } while ($watch.Elapsed.TotalSeconds -lt 5)
    throw 'Did not observe archive creation.'
}
$cancelId = Start-FileJob ($change + @{destination="$limits\cancelled.7z"})
Wait-ArchiveCreation $cancelId
$ack = Invoke-FileCheck @{} 200 "/job/$cancelId/cancel"
$cancelled = Wait-FileJob $cancelId 'cancelled'
if (!$ack.data.accepted -or !$cancelled.cancel_requested -or (Test-Path "$limits\cancelled.7z") -or
    @(Get-ChildItem -LiteralPath "$stage\Work\Temp" -Filter 'archive-*').Count) { throw 'Cancelled archive left output or scratch.' }
Assert-FileContent "$sourceDir\payload.bin" $random
$changedId = Start-FileJob ($change + @{destination="$limits\changed.7z"})
Wait-ArchiveCreation $changedId
[IO.File]::WriteAllBytes("$sourceDir\added.bin",$bytes)
$result = (Wait-FileJob $changedId).result
if ($result.source_deleted -ne $false -or $result.delete_reason -ne 'source_changed' -or
    $result.deleted_count -ne 0 -or !(Test-Path "$limits\changed.7z")) { throw 'A changed tree was not retained.' }
Assert-FileContent "$sourceDir\payload.bin" $random
Assert-FileContent "$sourceDir\added.bin" $bytes
Write-Output 'PASS active archive cancel and changed source tree; no original removed'

# After 7-Zip finishes writing, change just the first byte in place and restore the time.
# Size, timestamp and file identity still match. Both checks must catch the content change.
foreach ($check in 'full','sample') {
    $itemPath = "$limits\mismatch-$check.bin"
    $outputPath = "$limits\mismatch-$check.7z"
    [IO.File]::WriteAllBytes($itemPath,$random)
    $mtime = [IO.File]::GetLastWriteTimeUtc($itemPath)
    $jobId = Start-FileJob @{op='compress';path=$itemPath;format='7z';method='copy';destination=$outputPath
        archive_test=$true;delete_source=$true;delete_verification=$check}
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $observed = (Get-FileReply "/job/$jobId").data
        if ($observed.state -ne 'running' -or $observed.progress_percent -gt 55 -or $clock.Elapsed.TotalSeconds -gt 5) {
            throw "Missed the post-compression comparison window for $check."
        }
        if ($observed.progress_percent -eq 55) { break }
        Start-Sleep -Milliseconds 5
    } while ($true)
    $changed = [byte[]]$random.Clone()
    $changed[0] = $changed[0] -bxor 255
    $writer = [IO.File]::OpenWrite($itemPath)
    try { $writer.WriteByte($changed[0]) } finally { $writer.Dispose() }
    [IO.File]::SetLastWriteTimeUtc($itemPath,$mtime)
    $result = (Wait-FileJob $jobId).result
    $reason = if ($check -eq 'full') { 'hash_mismatch' } else { 'sample_mismatch' }
    if ($result.delete_reason -ne $reason -or $result.deleted_count -ne 0 -or $result.source_deleted -ne $false -or
        $result.retained_count -ne 1) { throw "Expected $reason, got $($result.delete_reason)." }
    Assert-FileContent $itemPath $changed
    $outDir = "$limits\restore-$check"
    $null = Wait-FileJob (Start-FileJob @{op='extract';path=$outputPath;destination=$outDir})
    Assert-FileContent "$outDir\mismatch-$check.bin" $random
    Write-Output "PASS $reason kept the changed source and restored the original bytes from the archive"
}

# Make the second file read-only. Check the reported partial result against actual survivors.
$partialDir = [IO.Directory]::CreateDirectory("$limits\part-delete").FullName
foreach ($leaf in 'a.bin','b.bin') { [IO.File]::WriteAllBytes("$partialDir\$leaf",$random[0..255]) }
$order = [IO.Directory]::GetFiles($partialDir)
[IO.File]::SetAttributes($order[1],[IO.FileAttributes]::ReadOnly)
try {
    $partialPath = "$limits\part-delete.7z"
    $result = (Wait-FileJob (Start-FileJob @{op='compress';path=$partialDir;format='7z';destination=$partialPath
        delete_source=$true;delete_verification='full'})).result
    if ($result.source_deleted -ne $false -or $result.delete_reason -ne 'delete_failed' -or
        $result.deleted_count -ne 1 -or $result.retained_count -ne 2 -or (Test-Path -LiteralPath $order[0])) {
        throw "Expected one deletion and a retained read-only file: $($result.delete_reason) / $($result.deleted_count)"
    }
    Assert-FileContent $order[1] $random[0..255]
    $restoredDir = "$limits\restore-part"
    $null = Wait-FileJob (Start-FileJob @{op='extract';path=$partialPath;destination=$restoredDir})
    foreach ($leaf in 'a.bin','b.bin') { Assert-FileContent "$restoredDir\part-delete\$leaf" $random[0..255] }
    Write-Output 'PASS partial deletion reported exactly, both original files recovered from the archive'
} finally {
    if ([IO.File]::Exists($order[1])) { [IO.File]::SetAttributes($order[1],[IO.FileAttributes]::Normal) }
}
