# Isolated file-only checks. Do not exercise the desktop or request a restart.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite FileContracts'
}
$folder = [IO.Directory]::CreateDirectory("$base\contracts").FullName
$target = "$folder\original.txt"
[IO.File]::WriteAllText($target, 'first')
$first = @{op='write';path=$target;text='-second';append=$true}
foreach ($op in 'app','status','not_a_file_op','batch','compress','extract','upload','download') {
    $id = "file-only-$op"
    $request = @{op='batch';items=@($first,@{op=$op;path=$folder});client_request_id=$id}
    try { $null = Invoke-FileCheck $request 400 }
    finally {
        if ([IO.File]::ReadAllText($target) -cne 'first') { throw "Batch ran before rejecting '$op'." }
    }
    $null = Get-FileReply "/requests?client_request_id=$id" 404
}
# A bad argument on a supported file operation is still a per-item error.
$mixed = @{op='batch';client_request_id='file-only-app';items=@(
    $first
    @{op='read_range';path=$target;offset=0;length=0}
    @{op='write';path=$target;text='unexpected'}
    @{op='read';path=$target}
    @{op='delete'}
    @{op='move';path=$target}
    @{op='write';path=$target;append='yes';text='invalid'}
    @{op='delete';path=$target}
)}
$reply = (Invoke-FileCheck $mixed).data
if (!$reply.partial -or $reply.succeeded_count -ne 2 -or $reply.failed_count -ne 4 -or $reply.skipped_count -ne 2 -or
    $reply.results[1].error.code -ne 'invalid_request' -or $reply.results[2].reason -ne 'prior_failure' -or
    ($reply.results[4..6].error.code -join ',') -cne 'invalid_request,invalid_request,invalid_request' -or
    $reply.results[7].reason -ne 'prior_failure' -or
    $reply.results[3].data.text -cne 'first-second' -or (Invoke-FileCheck $mixed).data.state -ne 'done' -or
    [IO.File]::ReadAllText($target) -cne 'first-second') { throw 'Partial results or retry behavior changed.' }
Write-Output 'PASS batch operation preflight, no early writes or receipts, per-item errors, corrected ID and replay'

$inputDir = [IO.Directory]::CreateDirectory("$folder\source").FullName
[IO.File]::WriteAllText("$inputDir\keep.txt", 'visible')
$inside = [IO.Directory]::CreateDirectory("$folder\filtered\skip\nested").FullName
[IO.File]::WriteAllText("$inside\secret.txt", 'excluded')
$alias = "$folder\alias"
$null = New-Item -ItemType Junction -Path $alias -Target $inside
try {
    $denied = Invoke-FileCheck @{op='info';path="$alias\secret.txt"} 403
    if (($denied | ConvertTo-Json -Compress -Depth 5) -match 'nested') {
        throw 'Alias reveals the resolved name inside an excluded folder.'
    }
    Write-Output 'PASS alias to excluded folder does not disclose inner name'
} finally {
    $junction = Get-Item -LiteralPath $alias -Force
    if ($junction.LinkType -ne 'Junction' -or $junction.LinkTarget -ne $inside) { throw 'Unexpected fixture alias.' }
    [IO.Directory]::Delete($alias, $false)
}
$dest = "$folder\out"
$copy = (Invoke-FileCheck @{op='copy';path=$inputDir;destination=$dest}).data
if ($copy.skipped.excluded -ne 0 -or [IO.File]::ReadAllText("$dest\keep.txt") -cne 'visible' -or
    (Test-Path -LiteralPath "$dest\skip")) { throw 'Copy omitted unrelated data or touched an excluded child.' }
Write-Output 'PASS copy into the parent of a missing excluded child'

$skip = [IO.Directory]::CreateDirectory("$inputDir\skip\nested").FullName
[IO.File]::WriteAllText("$skip\inside.txt", 'retained')
[void][IO.Directory]::CreateDirectory("$inputDir\folder")
[IO.File]::WriteAllText("$inputDir\folder\omit.txt", 'omit')
[IO.File]::WriteAllText("$inputDir\folder\keep.txt", 'nested-visible')
[IO.File]::WriteAllText("$inputDir\skipper.txt", 'prefix')
$copyRoot = "$folder\copy"
$copyRequest = @{op='copy';path=$inputDir;destination=$copyRoot;client_request_id='copy-exclusions'}
$data = (Invoke-FileCheck $copyRequest).data
if ($data.skipped.excluded -ne 2 -or $data.skipped.links -or $data.skipped.unreadable -or
    (Test-Path -LiteralPath "$copyRoot\skip") -or (Test-Path -LiteralPath "$copyRoot\folder\omit.txt") -or
    [IO.File]::ReadAllText("$copyRoot\folder\keep.txt") -cne 'nested-visible' -or
    [IO.File]::ReadAllText("$copyRoot\skipper.txt") -cne 'prefix' -or [IO.File]::ReadAllText("$skip\inside.txt") -cne 'retained' -or
    (Invoke-FileCheck $copyRequest).data.state -ne 'done') { throw 'Destination branch filtering, count or replay failed.' }
$null = Invoke-FileCheck @{op='copy';path=$inputDir;destination="$copyRoot\skip"} 403
$null = Invoke-FileCheck @{op='move';path=$inputDir;destination="$folder\filtered"} 403
if (![IO.Directory]::Exists($inputDir)) { throw 'Rejected move changed the source.' }
Write-Output 'PASS copy destination exclusions, single branch counts, sibling names, source retention, direct denial and move protection'

# Same tree for list, search and size. Reserve timings for the standalone short check.
$scan = "$folder\filtered"
$leaf = [IO.Directory]::CreateDirectory("$scan\visible\deep").FullName
$files = 100
$bytes = [Text.Encoding]::UTF8.GetBytes('測定用 needle')
for ($i=0; $i -lt $files; $i++) { [IO.File]::WriteAllBytes("$leaf\$i.txt", $bytes) }
$scanLink = "$scan\visible\link"
$null = New-Item -ItemType Junction -Path $scanLink -Target $leaf
try {
    $times = @()
    $rounds = if ($Suite -eq 'FileContracts') { 6 } else { 1 }
    for ($i=0; $i -lt $rounds; $i++) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $size = (Invoke-FileCheck @{op='directory_size';path=$scan}).data
        $watch.Stop()
        if (!$size.partial -or $size.skipped.excluded -ne 1 -or $size.skipped.links -ne 1 -or
            $size.skipped.unreadable -or $size.file_count -ne $files -or $size.directory_count -ne 2 -or
            $size.bytes -ne $files*$bytes.Length) { throw 'Wrong filtered recursive totals.' }
        if ($i) { $times += $watch.Elapsed.TotalMilliseconds }
    }
    if ($times.Count) {
        Write-Output ("directory_size over 100 files, 2 directories, median of 5: {0:F2} ms" -f ($times | Sort-Object)[2])
    }
    $full = (Invoke-FileCheck @{op='list';path=$leaf}).data.entries
    $search = (Invoke-FileCheck @{op='search';path=$scan;entry_type='file';pattern='*.txt'}).data
    $flat = (Invoke-FileCheck @{op='search';path=$scan;recursive=$false;pattern='*'}).data
    $text = (Wait-FileJob (Start-FileJob @{op='search_text';path=$scan;query='needle';job=$true})).result
    if ($full.Count -ne $files -or $search.count -ne $files -or $search.truncated -or
        $search.skipped.excluded -ne 1 -or $search.skipped.links -ne 1 -or
        (Compare-Object $full $search.entries -Property path,name,is_directory,size,modified_at) -or
        $flat.count -ne 1 -or $flat.entries[0].name -cne 'visible' -or $flat.skipped.excluded -ne 1 -or $flat.skipped.links -or
        $text.count -ne $files -or $text.skipped.excluded -ne 1 -or $text.skipped.links -ne 1 -or
        @($text.matches | Where-Object { $_.preview -cne 'needle' -or $_.column -ne 5 }).Count) {
        throw 'List, search, nonrecursive search or text job lost file metadata or skipped counts.'
    }
    Write-Output 'PASS list and search metadata, nested size, nonrecursive search, async text search, exclusions and links'
} finally {
    $junction = Get-Item -LiteralPath $scanLink -Force
    if ($junction.LinkType -ne 'Junction' -or $junction.LinkTarget -ne $leaf) { throw 'Unexpected scan fixture junction.' }
    [IO.Directory]::Delete($scanLink, $false)
}
