# Dot-sourced from Test-Files.ps1, never the installed server.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite Files'
}
function Test-FileDownload([string]$Path, [byte[]]$Bytes) {
    $url = "$origin/file/download?path=$([Uri]::EscapeDataString($Path))"
    $response = $http.GetAsync($url).GetAwaiter().GetResult()
    try {
        $actualBytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        if (!$response.IsSuccessStatusCode -or $response.Content.Headers.ContentType.MediaType -ne 'application/octet-stream' -or
            $response.Content.Headers.ContentLength -ne $Bytes.Length -or (Get-FileDigest $actualBytes) -cne (Get-FileDigest $Bytes)) {
            throw 'Downloaded file differs.'
        }
    } finally { $response.Dispose() }
}

$oldPath = "$base\legacy-a.txt"
$newPath = "$base\legacy-b.txt"
$legacyId = 'x' * 128
$null = Invoke-FileCheck @{Op='write';Path=$oldPath;Text='first';CLIENT_REQUEST_ID=$legacyId;extra='ignored'}
$null = Invoke-FileCheck @{op='write';path=$newPath;text='no';client_request_id=($legacyId+'x')} 400
$null = Send-FileBytes $newPath ([byte[]](1,2)) ($legacyId+'x') 400
$record = (Invoke-FileCheck @{op='write';path=$newPath;text='second';client_request_id=$legacyId}).data
if ($record.state -ne 'done' -or $record.endpoint -ne '/file' -or (Test-Path -LiteralPath $newPath) -or
    (Invoke-FileCheck @{OP='read';PATH=$oldPath;unknown=42;client_request_id='reader'}).data.text -cne 'first') {
    throw 'A V1 duplicate was executed or the legacy body was rejected.'
}
$null = Invoke-FileCheck @{op='batch';items=@(@{op='mkdir';path=$newPath});client_request_id=$legacyId} 400
$null = Invoke-FileCheck @{op='hash';path=$oldPath;extra='v2'} 400
$null = Invoke-FileCheck @{op='list';path=$base;offset=0;limit=1;extra='paged'} 400
# Keep the file-only suite independent of desktop and system endpoint checks.
if ($Suite -ne 'FileContracts') {
    foreach ($route in '/file','/input','/ui','/app','/system') {
        $badType = [Net.Http.StringContent]::new('{}',[Text.Encoding]::UTF8,'text/plain')
        try { $null = Read-FileReply ($http.PostAsync("$origin$route",$badType).GetAwaiter().GetResult()) 400 $route }
        finally { $badType.Dispose() }
    }
    Write-Output 'PASS V1 key casing and extras, old replay without a second write, mixed-ID conflict, strict V2, common content type'

    if (!(Test-Stage9Health (Get-FileReply '/health').data @('file','job','app','system','requests'))) {
        throw 'Missing an integrated feature or incorrect host version.'
    }
    # No runnable payload. An invalid file job must fail before recording a receipt or a job.
    $badJobId = 'invalid-file-job'
    $badJob = Invoke-FileCheck @{op='hash';path=$oldPath;algorithm='invalid';job=$true;client_request_id=$badJobId} 400
    if ($badJob.error.retryable -isnot [bool] -or $badJob.error.retryable -or !$badJob.error.message) {
        throw 'Malformed file job should return a non-retryable error with an explanation.'
    }
    $null = Invoke-FileCheck @{} 404 '/unknown-endpoint'
    $null = Get-FileReply "/requests?client_request_id=$badJobId" 404
    $badJobList = (Get-FileReply "/job?client_request_id=$badJobId").data.jobs
    if ($badJobList -isnot [array] -or $badJobList.Count -ne 0) {
        throw 'Expected an empty job list after file validation failed.'
    }
    Write-Output 'PASS invalid file job rejected before receipt and job creation, unknown route 404'

    # Preserve the read-only application error checks in the non-interactive suite.
    $missingWindow = Invoke-FileCheck @{op='status';window_id='missing-fixture'} 404 '/app'
    if ($missingWindow.error.retryable -isnot [bool] -or $missingWindow.error.retryable) {
        throw 'Unexpected retry flag on a missing window.'
    }
    foreach ($bad in '', '{', '[]', '{"op":"status","op":"status"}', '{"op":"status","window_id":" "}') {
        $invalid = [Net.Http.StringContent]::new($bad, [Text.Encoding]::UTF8, 'application/json')
        try {
            $rejected = Read-FileReply ($http.PostAsync("$origin/app",$invalid).GetAwaiter().GetResult()) 400 '/app'
            if ($rejected.error.retryable -isnot [bool] -or $rejected.error.retryable) {
                throw 'Unexpected retry flag on an invalid request.'
            }
        } finally { $invalid.Dispose() }
    }
    Write-Output 'PASS read-only missing window 404 and malformed application requests 400'

    # Send raw JSON because PowerShell dictionaries cannot preserve duplicate keys.
    $position = (Invoke-FileCheck @{op='cursor_position'} 200 '/input').data
    $prefix = '{"op":"move","monitor":0,"width":640,"height":360,"layout_fingerprint":"' +
        $position.layout_fingerprint + '","y":53,"client_request_id":"duplicate-x",'
    foreach ($item in @(
        @{route='/input'; json=($prefix + '"x":10,"x":100}')}
        @{route='/input'; json=($prefix + '"x":10,"X":100}')}
        @{route='/ui'; json='{"pid":103,"pid":101}'}
        @{route='/ui'; json='{"pid":103,"Pid":101}'}
    )) {
        $payload = [Net.Http.StringContent]::new($item.json, [Text.Encoding]::UTF8, 'application/json')
        try { $null = Read-FileReply ($http.PostAsync("$origin$($item.route)",$payload).GetAwaiter().GetResult()) 400 $item.route }
        finally { $payload.Dispose() }
    }
    $after = (Invoke-FileCheck @{op='cursor_position'} 200 '/input').data
    if ($after.x -ne $position.x -or $after.y -ne $position.y) { throw 'Duplicate coordinates moved the synthetic cursor.' }
    $null = Get-FileReply '/requests?client_request_id=duplicate-x' 404
    Write-Output 'PASS repeated input and UI keys, including mixed case, rejected without movement or a new receipt'
}

$corpus = [IO.Directory]::CreateDirectory("$base\本文").FullName
$nested = [IO.Directory]::CreateDirectory("$corpus\配下").FullName
$utf8 = [Text.Encoding]::UTF8
$sample = '前行' + [Environment]::NewLine + '🎯aNeEdLe needle' + [Environment]::NewLine + 'needle' + ('x' * 193) + '🎯終'
[IO.File]::WriteAllText("$corpus\A.txt", $sample, $utf8)
[IO.File]::WriteAllText("$nested\B.TXT", '日本語needle', [Text.Encoding]::GetEncoding(932))
[IO.File]::WriteAllBytes("$corpus\invalid.txt", [byte[]](0x81))
[IO.File]::WriteAllBytes("$corpus\binary.txt", [byte[]](0,1,2,3))
[IO.File]::WriteAllText("$corpus\other.txt", 'needle', [Text.Encoding]::Unicode)
$search = @{ op = 'search_text'; path = $corpus; query = 'needle'; pattern = '*.txt'; limit = 3 }
$hit = (Invoke-FileCheck $search).data
$lines = @($hit.matches | Sort-Object path,line_number)
$a = @($lines | Where-Object encoding -eq 'utf-8')
$b = @($lines | Where-Object encoding -eq 'cp932')
if ($hit.count -ne 3 -or $hit.truncated -ne $false -or $hit.skipped.binary -ne 1 -or $hit.skipped.unreadable -ne 2 -or
    $a.Count -ne 2 -or $b.Count -ne 1 -or $a[0].line_number -ne 2 -or $a[0].column -ne 4 -or
    $a[0].preview -cne 'NeEdLe needle' -or $a[0].preview_truncated -or $a[1].preview -cne ('needle' + 'x' * 193) -or
    !$a[1].preview_truncated -or $b[0].column -ne 4) { throw 'Text results, decoding, line boundary or UTF-16 offsets changed.' }
$search.limit = 2
$hit = (Invoke-FileCheck $search).data
if ($hit.count -ne 2 -or !$hit.truncated) { throw 'Expected one more match.' }
$search.recursive = $false
$search.case_sensitive = $true
$hit = (Invoke-FileCheck $search).data
if ($hit.count -ne 2 -or $hit.truncated -or $hit.matches[0].column -ne 11) { throw 'Case-sensitive or nonrecursive search differs.' }
$names = @{op = 'search'; path = $corpus; pattern = '?.txt'; entry_type = 'file'; limit = 2}
$hit = (Invoke-FileCheck $names).data
if ($hit.count -ne 2 -or $hit.truncated) { throw 'Exact search result limit.' }
$names.limit = 1
if (!(Invoke-FileCheck $names).data.truncated) { throw 'Expected filename truncation.' }
$names.pattern = 'bad\pattern'
$null = Invoke-FileCheck $names 400
if ((Invoke-FileCheck @{op='read'; path="$corpus\A.txt"}).data.text -cne $sample) { throw 'Legacy read differs.' }
$directoryHit = (Invoke-FileCheck @{op='search';path=$corpus;pattern='*';entry_type='directory'}).data
if ($directoryHit.count -ne 1 -or $directoryHit.entries[0].path -cne $nested) { throw 'Wrong directory selection.' }
$allKinds = (Invoke-FileCheck @{op='search';path=$corpus;pattern='*';entry_type='all'}).data
if ($allKinds.count -ne 6 -or $allKinds.truncated) { throw 'Wrong combined search count.' }
$caseMiss = (Invoke-FileCheck @{op='search';path=$corpus;pattern='b.txt';case_sensitive=$true}).data
if ($caseMiss.count -ne 0) { throw 'Case-sensitive filename mismatch.' }
$anyPattern = (Invoke-FileCheck @{op='search_text';path=$corpus;query='needle'}).data
if ($anyPattern.count -ne 3 -or $anyPattern.truncated) { throw 'Wrong matches with omitted pattern.' }
Write-Output 'PASS directory/all search, case-sensitive names, optional text pattern'
Write-Output 'PASS text UTF-8 BOM, CP932, UTF-16/invalid, binary, columns, preview, recursion, case, exact/extra hits'

$store = [IO.Directory]::CreateDirectory("$base\transfer").FullName
$blob = "$store\日本語 + #&.bin"
$bytes = [byte[]]::new(1MB + 7)
[Random]::new(94).NextBytes($bytes)
if ((Send-FileBytes $blob $bytes 'upload-case').data.bytes_written -ne $bytes.Length) { throw 'Upload length.' }
Assert-FileContent $blob $bytes
Test-FileDownload $blob $bytes
$hash = (Invoke-FileCheck @{op='hash'; path=$blob}).data
if ($hash.algorithm -ne 'sha256' -or $hash.hash -cne (Get-FileDigest $bytes) -or $hash.bytes -ne $bytes.Length) { throw 'SHA-256 differs.' }
foreach ($offset in 0,1MB,$bytes.Length) {
    $part = (Invoke-FileCheck @{op='read_range'; path=$blob; offset=$offset; length=1MB}).data
    $want = [Math]::Min(1MB,$bytes.Length - $offset)
    if ($part.bytes_read -ne $want -or $part.size -ne $bytes.Length -or $part.offset -ne $offset -or
        $part.eof -ne ($offset + $want -eq $bytes.Length) -or
        $part.content_base64 -cne [Convert]::ToBase64String($bytes,$offset,$want)) { throw "Range mismatch at $offset" }
}
foreach ($range in @(@{offset=$bytes.Length+1;length=1},@{offset=0;length=0},@{offset=0;length=1MB+1},@{offset=-1;length=1})) {
    $null = Invoke-FileCheck (@{op='read_range'; path=$blob} + $range) 400
}
$other = [byte[]](8,9,10)
[IO.File]::WriteAllBytes($blob,$other)
if ((Send-FileBytes $blob $bytes 'upload-case').data.state -ne 'done') { throw 'No upload replay record.' }
$null = Send-FileBytes $blob $other 'upload-case' 400
$changed = $bytes.Clone()
$changed[0] = $changed[0] -bxor 1
$null = Send-FileBytes $blob $changed 'upload-case' 400
$null = Send-FileBytes $newPath $bytes 'upload-case' 400
if (Test-Path -LiteralPath $newPath) { throw 'Transfer mismatch created another file.' }
$null = Send-FileBytes $blob $bytes 'wrong-mime' 400 'text/plain'
$null = Get-FileReply '/requests?client_request_id=wrong-mime' 404
$null = Send-FileBytes $blob ([byte[]]::new(0)) '' 400 'text/plain'
$null = Invoke-FileCheck @{op='write'; path=$blob; text='bad'; client_request_id='upload-case'} 400
Assert-FileContent $blob $other
$empty = "$store\empty"
$null = Send-FileBytes $empty ([byte[]]::new(0))
Test-FileDownload $empty ([byte[]]::new(0))
Write-Output 'PASS 1 MiB+7 and empty upload/download, SHA-256, exact/crossing/beyond EOF, idempotent replay, conflicts'

foreach ($case in 'missing','blank','repeated','chunked') {
    $id = "preflight-$case"
    $dest = "$store\$id.bin"
    $encoded = [uri]::EscapeDataString($dest)
    $suffix = switch ($case) {
        missing { '' }
        blank { '&path=' }
        repeated { "&path=$encoded&path=$encoded" }
        chunked { "&path=$encoded" }
    }
    $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,
        "$origin/file/upload?client_request_id=$id$suffix")
    try {
        $message.Content = [Net.Http.ByteArrayContent]::new([byte[]](7))
        $message.Content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/octet-stream')
        if ($case -eq 'chunked') { $message.Headers.TransferEncodingChunked = $true }
        $null = Read-FileReply ($http.SendAsync($message).GetAwaiter().GetResult()) 400 $case
    } finally { $message.Dispose() }
    $null = Get-FileReply "/requests?client_request_id=$id" 404
    if (Test-Path -LiteralPath $dest) { throw "Created a file before receiving a valid upload: $case" }
    $null = Send-FileBytes $dest ([byte[]](8)) $id
    if ((Get-FileReply "/requests?client_request_id=$id").data.state -ne 'done') { throw "Lost the corrected request: $case" }
    Assert-FileContent $dest ([byte[]](8))
}
Write-Output 'PASS missing, blank, repeated path or missing length: 400, no receipt, corrected upload reuses ID'

$branch = [IO.Directory]::CreateDirectory("$base\branch").FullName
$excluded = [IO.Directory]::CreateDirectory("$branch\excluded").FullName
$inside = "$excluded\非表示.txt"
[IO.File]::WriteAllText($inside,'excluded')
$visible = [IO.Directory]::CreateDirectory("$branch\visible").FullName
[IO.File]::WriteAllBytes("$visible\正常.txt",$other)
$link = Join-Path $branch 'link'
$null = New-Item -ItemType Junction -Path $link -Target $visible
try {
    foreach ($path in $inside,"$link\正常.txt") {
        $null = Invoke-FileCheck @{op='read';path=$path} 403
        $null = Get-FileReply "/file/download?path=$([Uri]::EscapeDataString($path))" 403
        $null = Send-FileBytes $path $other '' 403
    }
    foreach ($request in @(@{op='list'},@{op='list';offset=0;limit=1},@{op='list';offset=1;limit=1},
        @{op='search';pattern='*'},@{op='search_text';query='excluded'},@{op='directory_size'})) {
        $data = (Invoke-FileCheck ($request + @{path=$branch})).data
        if ($data.skipped.excluded -ne 1 -or $data.skipped.links -ne 1 -or
            ($data | ConvertTo-Json -Compress -Depth 6) -match '非表示|\\excluded|\\link') { throw "Excluded branch in $($request.op)" }
        if ($request.op -eq 'list' -and ($data.entries.Count -ne (1 - [int]$request.offset) -or
            ($request.offset -ne 1 -and $data.entries[0].path -cne $visible))) { throw 'Visible list or page differs.' }
        if ($request.op -eq 'search_text' -and $data.count -ne 0) { throw 'Excluded content matched.' }
        if ($request.op -eq 'directory_size' -and (!$data.partial -or $data.bytes -ne 3 -or
            $data.file_count -ne 1 -or $data.directory_count -ne 1)) { throw 'Unexpected partial size.' }
    }
    $copyRoot = "$base\filtered-copy"
    $folderResult = (Invoke-FileCheck @{Op='copy';Path=$branch;Destination=$copyRoot;unknown=1}).data
    if ($folderResult.skipped.excluded -ne 1 -or $folderResult.skipped.links -ne 1 -or
        (Test-Path -LiteralPath "$copyRoot\excluded") -or (Test-Path -LiteralPath "$copyRoot\link") -or
        [IO.Directory]::GetFileSystemEntries($copyRoot).Length -ne 1) { throw 'Folder copy did not skip excluded and linked children.' }
    Assert-FileContent "$copyRoot\visible\正常.txt" $other
    $null = Send-FileBytes $inside $other 'denied-upload' 403
    $denied = (Send-FileBytes $inside $other 'denied-upload').data
    if ($denied.state -ne 'failed' -or $denied.error_code -ne 'forbidden') { throw 'Missing failed receipt after full reception.' }
    $different = $other.Clone()
    $different[0] = $different[0] -bxor 1
    $null = Send-FileBytes $inside $different 'denied-upload' 400
    Write-Output 'PASS skipped counts and folder contents, failed after full reception still compares the upload body'
    $null = Invoke-FileCheck @{op='move';path=$branch;destination="$base\shifted"} 403
    $null = Invoke-FileCheck @{op='delete';path=$branch;recursive=$true} 403
    if ([IO.File]::ReadAllText($inside) -cne 'excluded' -or (Test-Path "$base\shifted")) { throw 'Excluded item changed.' }
    Assert-FileContent "$visible\正常.txt" $other
} finally {
    $item = Get-Item -LiteralPath $link -Force
    if ($item.LinkType -ne 'Junction' -or $item.LinkTarget -ne $visible) { throw 'Unexpected junction target.' }
    [IO.Directory]::Delete($link,$false)
}
Write-Output 'PASS exclusions and local junction, direct read/transfer denial, parent protection, list, search, partial size'

# Both the paged and full paths must use the same current metadata and skipped counts.
$listing = [IO.Directory]::CreateDirectory("$base\listing").FullName
$listed = "$listing\A.txt"
$alternate = "$base\alternate-name.txt"
[IO.File]::WriteAllBytes($listed, [byte[]]::new(0))
$null = New-Item -ItemType HardLink -Path $alternate -Target $listed
$null = [IO.Directory]::CreateDirectory("$listing\B")
[IO.File]::WriteAllText("$listing\C.txt", 'hidden')
[IO.File]::SetAttributes("$listing\C.txt", [IO.FileAttributes]::Hidden)
$null = [IO.Directory]::CreateDirectory("$listing\masked")
$aliasPath = "$base\list-alias"
$null = New-Item -ItemType Junction -Path $aliasPath -Target $listing
try {
    foreach ($size in 0,37) {
        if ($size) { [IO.File]::WriteAllBytes($alternate, [byte[]]::new($size)) }
        $stamp = [datetime]::Parse('2025-06-10T13:20:41.9137265Z').ToUniversalTime().AddSeconds($size)
        [IO.File]::SetLastWriteTimeUtc($alternate, $stamp)
        $listRequest = @{op='list';path=$listing}
        $complete = (Invoke-FileCheck $listRequest).data
        $page = (Invoke-FileCheck ($listRequest + @{offset=0;limit=2})).data
        if ($complete.entries.Count -ne 3 -or ($complete.entries.name -join ',') -cne 'A.txt,B,C.txt' -or
            $page.entries.Count -ne 2 -or !$page.has_more -or $page.next_offset -ne 2) {
            throw 'The hidden file, directory, page boundary or resolved exclusion differs.'
        }
        foreach ($reply in $complete,$page) {
            $file = $reply.entries[0]
            if ($reply.skipped.excluded -ne 1 -or $reply.skipped.links -or $reply.skipped.unreadable -or
                $file.path -cne $listed -or $file.is_directory -or $null -eq $file.size -or $file.size -ne $size -or
                ([datetime]$file.modified_at).ToUniversalTime() -ne [IO.File]::GetLastWriteTimeUtc($listed) -or
                !$reply.entries[1].is_directory -or $null -ne $reply.entries[1].size) {
                throw 'The list lost file metadata, directory semantics or skipped counts.'
            }
        }
    }
} finally {
    $aliasItem = Get-Item -LiteralPath $aliasPath -Force
    if ($aliasItem.LinkType -ne 'Junction' -or $aliasItem.LinkTarget -ne $listing) { throw 'Unexpected list alias.' }
    [IO.Directory]::Delete($aliasPath, $false)
}
Write-Output 'PASS full/paged metadata, writes through hard link, hidden entry and resolved exclusion via alias'

$legacy = "$store\original.txt"
$created = "$store\created.txt"
$null = Invoke-FileCheck @{op='write';path=$legacy;text='original'}
$attr = (Invoke-FileCheck @{op='attributes';path=$legacy;set=@{read_only=$true;hidden=$true}}).data
if (!$attr.read_only -or !$attr.hidden -or !$attr.changed) { throw 'Attributes not set.' }
$attr = (Invoke-FileCheck @{op='attributes';path=$legacy;set=@{read_only=$false}}).data
if ($attr.read_only -or !$attr.hidden -or !$attr.changed) { throw 'Unspecified attribute changed.' }
$attr = (Invoke-FileCheck @{op='attributes';path=$legacy;set=@{hidden=$false}}).data
if ($attr.hidden -or !$attr.changed -or (Invoke-FileCheck @{op='attributes';path=$legacy}).data.changed) { throw 'Attribute readback.' }
$items = @(
    @{op='write';path=$legacy;text='!';append=$true}
    @{op='info';path="$store\missing"}
    @{op='delete';path=$legacy}
    @{op='move';path=$legacy;destination="$store\moved"}
    @{op='attributes';path=$legacy;set=@{read_only=$true}}
    @{op='write';path=$legacy;text='changed'}
    @{op='write';path=$legacy;text='changed';append=$true}
    @{op='copy';path=$blob;destination=$legacy}
    @{op='write';path=$created;text='new'}
    @{op='read';path=$legacy}
)
$batch = @{op='batch';items=$items;client_request_id='batch-check'}
$reply = (Invoke-FileCheck $batch).data
if (!$reply.partial -or $reply.succeeded_count -ne 3 -or $reply.failed_count -ne 1 -or $reply.skipped_count -ne 6 -or
    $reply.results[1].error.code -ne 'not_found' -or $reply.results[9].data.text -cne 'original!' -or
    [IO.File]::ReadAllText($created) -cne 'new') { throw 'Unexpected partial batch result.' }
foreach ($index in 2..7) {
    $item = $reply.results[$index]
    if ($item.index -ne $index -or $item.status -ne 'skipped' -or $item.reason -ne 'prior_failure') { throw "Unsafe batch step $index" }
}
$items[0] = [ordered]@{path=$legacy;append=$true;text='!';op='write'}
if ((Invoke-FileCheck $batch).data.state -ne 'done') { throw 'Reordered keys must replay the same record.' }
[Array]::Reverse($items)
$null = Invoke-FileCheck $batch 400
$null = Invoke-FileCheck @{op='write';path=$newPath;text='no';client_request_id='batch-check'} 400
$none = (Invoke-FileCheck @{op='batch';items=@(@{op='info';path="$store\missing"},@{op='delete';path=$legacy})} 404)
if ($none.error.code -ne 'not_found' -or $none.data.skipped_count -ne 1 -or $none.data.succeeded_count -ne 0) { throw 'Lost all-failed batch details.' }
$null = Invoke-FileCheck @{op='batch';items=@(@{op='delete';path=$legacy},@{op='hash';path=$blob;job=$true})} 400
if ([IO.File]::ReadAllText($legacy) -cne 'original!' -or (Get-Item $legacy).IsReadOnly) { throw 'Batch replay or preflight changed the original.' }
$null = Invoke-FileCheck @{op='copy';path=$legacy;destination="$store\copy"}
$null = Invoke-FileCheck @{op='move';path="$store\copy";destination="$store\moved"}
if ([IO.File]::ReadAllText("$store\moved") -cne 'original!' -or [IO.File]::Exists("$store\copy")) { throw 'Legacy copy/move failed.' }
$null = Invoke-FileCheck @{op='delete';path="$store\moved"}
if ([IO.File]::Exists("$store\moved")) { throw 'Legacy delete failed.' }
Write-Output 'PASS attributes, V1 read/write/copy/move/delete, protected partial batch, replay, order, preflight, all failed'
