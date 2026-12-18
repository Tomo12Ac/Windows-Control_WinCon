# Real installed 7-Zip, disposable local originals only. Run via Test-Files.ps1.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite Archives'
}
function Invoke-ArchiveCheck([hashtable]$Request, [string]$Outcome = 'succeeded') {
    $job = Wait-FileJob (Start-FileJob $Request) $Outcome
    if (@(Get-ChildItem -LiteralPath "$stage\Work\Temp" -Force -Filter 'archive-*').Count) { throw 'Archive temp folder left behind.' }
    if ($Outcome -eq 'failed' -and ($null -ne $job.result -or !$job.error.code -or $job.data.cleanup_incomplete -ne $false)) {
        throw 'Archive failure details not preserved.'
    }
    return $job
}
function Get-RestoredTree([string]$Folder) {
    $tree = Get-ChildItem -LiteralPath $Folder -Recurse -Force | Sort-Object FullName | ForEach-Object {
        $value = if ($_.PSIsContainer) { 'directory' } else { (Get-FileHash -LiteralPath $_.FullName).Hash }
        [IO.Path]::GetRelativePath($Folder,$_.FullName) + '|' + $value
    }
    $tree -join [Environment]::NewLine
}
$arcDir = [IO.Directory]::CreateDirectory("$base\archives").FullName
$setName = '試験 一式'
$source = [IO.Directory]::CreateDirectory("$arcDir\$setName").FullName
[void][IO.Directory]::CreateDirectory("$source\sub")
[void][IO.Directory]::CreateDirectory("$source\空フォルダ")
$samples = [ordered]@{
    '先頭.txt' = [Text.Encoding]::UTF8.GetBytes('WinCon 原本')
    'empty.bin' = [byte[]]::new(0)
    'sub\data.bin' = [byte[]](0..255)
}
$total = 0
foreach ($key in $samples.Keys) {
    $total += $samples[$key].Length
    [IO.File]::WriteAllBytes("$source\$key",$samples[$key])
}
$optionsByFormat = @{
    '7z' = @{level=3;method='lzma2';threads=1;dictionary_bytes=1MB;solid_block_bytes=0;memory_limit_bytes=128MB}
    'zip' = @{method='deflate';level=5;threads=1}
    'tar' = @{method='copy'}
    'wim' = @{level=0}
}
foreach ($format in '7z','zip','tar','wim') {
    $archive = "$arcDir\set.$format"
    $dest = "$arcDir\roundtrip-$format"
    $create = @{op='compress';path=$source;destination=$archive;format=$format;archive_test=$true} + $optionsByFormat[$format]
    $result = (Invoke-ArchiveCheck $create).result
    if ($result.files_processed -ne 3 -or $result.bytes_processed -ne $total -or $result.partial -or
        $null -ne $result.source_deleted -or $result.format -ne $format) { throw "Wrong $format creation summary." }
    $null = Invoke-FileCheck $create 400
    $result = (Invoke-ArchiveCheck @{op='extract';path=$archive;destination=$dest}).result
    if ($result.files_processed -ne 3 -or $result.bytes_processed -ne $total -or $result.format -ne $format -or
        $result.partial -or ![IO.Directory]::Exists("$dest\$setName\空フォルダ")) { throw "Wrong $format extraction summary." }
    foreach ($key in $samples.Keys) {
        Assert-FileContent "$dest\$setName\$key" $samples[$key]
        Assert-FileContent "$source\$key" $samples[$key]
    }
    Write-Output "PASS $format options, archive_test, 3 files, empty directory, SHA-256, source retained"
}
$target = "$arcDir\roundtrip-7z\$setName\先頭.txt"
$extract = @{op='extract';path="$arcDir\set.7z";destination="$arcDir\roundtrip-7z"}
$marker = [byte[]](1,3,5)
[IO.File]::WriteAllBytes($target,$marker)
[IO.File]::SetLastWriteTimeUtc($target,[DateTime]::UtcNow.AddMinutes(5))
$failed = Invoke-ArchiveCheck $extract 'failed'
if ($failed.error.code -ne 'invalid_request') { throw 'Unexpected extraction conflict.' }
Assert-FileContent $target $marker
$updated = (Invoke-ArchiveCheck ($extract + @{conflict='update'})).result
if (!$updated.partial -or $updated.updated_skipped -lt 1) { throw 'Update did not skip a newer destination.' }
Assert-FileContent $target $marker
[IO.File]::SetLastWriteTimeUtc($target,[DateTime]::UtcNow.AddMinutes(-5))
$updated = (Invoke-ArchiveCheck ($extract + @{conflict='update'})).result
if ($updated.files_processed -ne 1) { throw 'Update did not replace exactly one older entry.' }
Assert-FileContent $target $samples['先頭.txt']
[IO.File]::WriteAllBytes($target,$marker)
$null = Invoke-ArchiveCheck ($extract + @{conflict='overwrite'})
Assert-FileContent $target $samples['先頭.txt']
$bad = "$arcDir\broken.7z"
[IO.File]::WriteAllBytes($bad, [byte[]](1,2,3,4,5))
$before = Get-RestoredTree $extract.destination
$failed = Invoke-ArchiveCheck @{op='extract';path=$bad;destination=$extract.destination;conflict='overwrite'} 'failed'
if ($failed.error.code -ne 'invalid_request') { throw "Unexpected error for unreadable archive: $($failed.error.code)" }
if (!$before -or (Get-RestoredTree $extract.destination) -cne $before) { throw 'Broken archive changed the destination tree.' }
Write-Output 'PASS default conflict refusal, newer and older update decisions, explicit overwrite, damaged archive cleanup'

$invalid = @{op='compress';path=$source;destination="$arcDir\invalid.7z";format='7z'}
foreach ($badOptions in @(@{level=4},@{level=0;method='lzma2'},@{memory_limit_bytes=1},
    @{delete_verification='skip'},@{job=$false},@{encrypt_names=$true})) {
    $null = Invoke-FileCheck ($invalid + $badOptions) 400
}
foreach ($otherFormat in 'zip','tar','wim') {
    $null = Invoke-FileCheck @{op='compress';format=$otherFormat;path=$source;destination=$invalid.destination;self_extract=$true} 400
}
if (Test-Path -LiteralPath $invalid.destination) { throw 'Bad option created output.' }
$null = Invoke-FileCheck @{op='compress';format='zip';path=$source;destination="$source\inside.zip"} 400
Write-Output 'PASS incompatible options and nested output rejected'

# Extract with the ordinary reader. The generated .exe is data only, never a process.
$sfx = "$arcDir\自己展開.exe"
$sfxRequest = @{op='compress';path=$source;destination=$sfx;format='7z';self_extract=$true;archive_test=$true}
$made = (Invoke-ArchiveCheck $sfxRequest).result
if ($made.format -ne '7z' -or $made.files_processed -ne 3 -or $made.bytes_processed -ne $total) { throw 'Wrong SFX result.' }
$null = Invoke-FileCheck $sfxRequest 400
$null = Invoke-ArchiveCheck ($sfxRequest + @{conflict='update'})
$sfxData = [IO.File]::ReadAllBytes($sfx)
if ($sfxData[0] -ne 77 -or $sfxData[1] -ne 90) { throw 'Missing self-extractor.' }
$expanded = "$arcDir\restored-sfx"
$restored = (Invoke-ArchiveCheck @{op='extract';path=$sfx;destination=$expanded}).result
if ($restored.format -ne '7z' -or $restored.files_processed -ne 3 -or
    ![IO.Directory]::Exists("$expanded\$setName\空フォルダ")) { throw 'Wrong SFX listing.' }
foreach ($key in $samples.Keys) {
    Assert-FileContent "$expanded\$setName\$key" $samples[$key]
    Assert-FileContent "$source\$key" $samples[$key]
}
Write-Output 'PASS standard 7z.sfx, conflict and update, archive test and SHA-256 roundtrip (output not launched)'
$existing = "$arcDir\convert.exe"
$single = @{op='compress';format='7z';path="$source\先頭.txt";destination=$existing}
$null = Invoke-ArchiveCheck $single
$converted = (Invoke-ArchiveCheck ($single + @{conflict='update';self_extract=$true;archive_test=$true})).result
if ($converted.files_processed -ne 0 -or $converted.updated_skipped -ne 1 -or
    [IO.File]::ReadAllBytes($existing)[0] -ne 77) { throw 'SFX conversion with zero changed members failed.' }
$null = Invoke-ArchiveCheck @{op='extract';path=$existing;destination="$arcDir\converted"}
Assert-FileContent "$arcDir\converted\先頭.txt" $samples['先頭.txt']
Write-Output 'PASS ordinary 7z to standard SFX with no members changed'

# Build local ZIP test cases with the framework writer. The entire tree stays inside the fixture.
$isolation = [IO.Directory]::CreateDirectory("$arcDir\paths").FullName
$guard = "$isolation\keep.txt"
[IO.File]::WriteAllBytes($guard,$marker)
foreach ($probe in @(
    @{name='parent';paths=@('../keep.txt');code='forbidden'},
    @{name='absolute';paths=@($guard.Replace('\','/'));code='forbidden'},
    @{name='overlap';paths=@('child','child/item.txt');code='invalid_request'},
    @{name='duplicate';paths=@('first.txt','FIRST.txt');code='invalid_request'}
)) {
    $inputFile = "$isolation\$($probe.name).zip"
    $folder = "$isolation\output-$($probe.name)"
    $writer = [IO.Compression.ZipFile]::Open($inputFile,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($member in @('harmless.txt') + $probe.paths) {
            $entry = $writer.CreateEntry($member).Open()
            try { $entry.WriteByte(77) } finally { $entry.Dispose() }
        }
    } finally { $writer.Dispose() }
    $failed = Invoke-ArchiveCheck @{op='extract';path=$inputFile;destination=$folder;conflict='overwrite'} 'failed'
    if ($failed.error.code -ne $probe.code -or (Test-Path -LiteralPath $folder)) {
        throw "Unexpected path handling for $($probe.name): $($failed.error.code)"
    }
    Assert-FileContent $guard $marker
}
Write-Output 'PASS reject parent, rooted, file/directory collision and duplicate members before writing any entry'

foreach ($mode in 'full','skip','sample') {
    $tree = [IO.Directory]::CreateDirectory("$arcDir\delete-$mode").FullName
    $archive = "$arcDir\delete-$mode.7z"
    $payloads = @{'短い.bin'=[byte[]](1..149);'zero.bin'=[byte[]]::new(0);'boundary.bin'=[byte[]](1..150)}
    foreach ($key in $payloads.Keys) { [IO.File]::WriteAllBytes("$tree\$key",$payloads[$key]) }
    $job = Invoke-ArchiveCheck @{op='compress';format='7z';path=$tree;destination=$archive;delete_source=$true;
        delete_verification=$mode;archive_test=$true}
    $outcome = $job.result
    if (!$outcome.source_deleted -or $outcome.deleted_count -ne 4 -or $outcome.retained_count -ne 0 -or
        $outcome.verification -ne $mode -or (Test-Path -LiteralPath $tree)) {
        throw "$mode fixture deletion incomplete: $($outcome.delete_reason) $($outcome.deleted_count) deleted"
    }
    $records = @(Get-ChildItem -LiteralPath "$stage\Logs" -Filter 'wincon-*.jsonl' |
        Select-String -SimpleMatch $job.job_id | ForEach-Object { $_.Line | ConvertFrom-Json } |
        Where-Object { $_.job_id -eq $job.job_id -and $_.verification -eq $mode })
    $expected = switch ($mode) { 'skip' { '0,0,0' } 'full' { '0,149,150' } 'sample' { '0,30,30,30,30,149' } }
    $verdict = if ($mode -eq 'skip') { 'skipped' } else { 'matched' }
    if ((($records | ForEach-Object { $_.length } | Sort-Object) -join ',') -ne $expected -or @($records | Where-Object result -ne $verdict).Count) {
        throw "$mode comparison ranges incorrect: $(($records | ForEach-Object { $_.length }) -join ',')"
    }
    $restored = "$arcDir\verify-$mode"
    $null = Invoke-ArchiveCheck @{op='extract';path=$archive;destination=$restored}
    foreach ($key in $payloads.Keys) { Assert-FileContent "$restored\delete-$mode\$key" $payloads[$key] }
    Write-Output "PASS $mode verification logs, 0/149/150 bytes, disposable originals removed, every file restored"
}
