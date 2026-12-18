# Explicit real NTFS checks. These are not part of the default suite.
if (!$server -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe" -or $base -ne "$runRoot\Bin-V2\Work\Stage7Fixture" -or
    $runName -cnotmatch '^[a-f0-9]{32}$' -or $Suite -notin 'Access','CrossVolume') {
    throw 'Use Test-Files.ps1 -Suite Access or CrossVolume.'
}
$bytes = [Text.Encoding]::UTF8.GetBytes('WinCon テスト')
if ($Suite -eq 'Access') {
    $folder = [IO.Directory]::CreateDirectory("$base\access").FullName
    $child = [IO.Directory]::CreateDirectory("$folder\closed").FullName
    [IO.File]::WriteAllBytes("$folder\visible.txt",$bytes)
    [IO.File]::WriteAllBytes("$child\hidden.txt",$bytes)
    $original = Get-Acl -LiteralPath $child
    $modified = Get-Acl -LiteralPath $child
    $deny = [Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.WindowsIdentity]::GetCurrent().User,'ListDirectory','Deny')
    $modified.AddAccessRule($deny)
    try {
        Set-Acl -LiteralPath $child -AclObject $modified
        try { [void][IO.Directory]::GetFileSystemEntries($child); throw 'Test subdirectory is still readable.' }
        catch [UnauthorizedAccessException] { }
        foreach ($op in 'list','directory_size','search') {
            $request = @{op=$op;path=$child}
            if ($op -eq 'search') { $request.pattern = '*' }
            $null = Invoke-FileCheck $request 403
        }
        $size = (Invoke-FileCheck @{op='directory_size';path=$folder}).data
        $names = (Invoke-FileCheck @{op='search';path=$folder;entry_type='file';pattern='*.txt'}).data
        if (!$size.partial -or $size.bytes -ne $bytes.Length -or $size.file_count -ne 1 -or
            $size.skipped.unreadable -ne 1 -or $names.skipped.unreadable -ne 1 -or
            $names.count -ne 1 -or $names.entries[0].name -cne 'visible.txt') { throw 'Incorrect denied branch accounting.' }
        $null = Invoke-FileCheck @{op='copy';path=$folder;destination="$base\copy"} 403
        $job = Wait-FileJob (Start-FileJob @{op='compress';path=$folder;destination="$base\blocked.zip";
            format='zip';delete_source=$true}) failed
        if ($job.error.code -ne 'forbidden' -or (Test-Path -LiteralPath "$base\copy") -or
            (Test-Path -LiteralPath "$base\blocked.zip")) { throw 'A denied source produced an incomplete output.' }
    } finally { Set-Acl -LiteralPath $child -AclObject $original }
    Assert-FileContent "$child\hidden.txt" $bytes
    Assert-FileContent "$folder\visible.txt" $bytes
    if ([IO.Directory]::GetFiles($child).Length -ne 1) { throw 'Failed to restore read access.' }
    Write-Output 'PASS NTFS root denial, one unreadable branch, copy/archive not published, originals intact, access restored'
    return
}

# CrossVolume is opt-in: use a new child of the current user's local Temp.
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath()) -Force).FullName.TrimEnd('\')
if ($tempRoot -ne (Join-Path $env:LOCALAPPDATA 'Temp') -or [IO.Path]::GetPathRoot($tempRoot) -ne 'C:\' -or
    [IO.Path]::GetPathRoot($base) -ne 'D:\' -or $harness -ne "$root\Bin-V2" -or
    ((Get-Item -LiteralPath $tempRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'UNVERIFIED expected dedicated D: fixture and local C: user Temp.'
}
$other = Join-Path $tempRoot "WinCon-volume-$runName"
$null = New-Item -ItemType Directory -Path $other -ErrorAction Stop
$source = "$base\original.txt"
$outbound = "$other\outbound.txt"
$retained = "$other\retained.txt"
try {
    [IO.File]::WriteAllBytes($source,$bytes)
    foreach ($pair in @(@($source,$outbound),@($outbound,$source))) {
        $r = (Invoke-FileCheck @{op='move';path=$pair[0];destination=$pair[1]}).data
        if ($r.path -ne $pair[1] -or [IO.File]::Exists($pair[0])) { throw 'Cross-volume move incomplete.' }
        Assert-FileContent $pair[1] $bytes
    }
    Write-Output 'PASS D: -> C: -> D: move, SHA-256 verified after each copy, source removed'
    # A read-only file can be copied, but deleting the original must fail.
    [IO.File]::SetAttributes($source,[IO.FileAttributes]::ReadOnly)
    $request = @{op='move';path=$source;destination=$retained;client_request_id="move-$runName"}
    $failure = Invoke-FileCheck $request 500
    $data = $failure.data
    if (!$data.copied -or $data.source_deleted -ne $false -or !$data.source_retained -or !$data.destination_retained -or
        $data.path -ne $source -or $data.destination -ne $retained -or
        (Invoke-FileCheck $request).data.state -ne 'failed') { throw 'Missing partial move state or duplicate receipt.' }
    Assert-FileContent $source $bytes
    Assert-FileContent $retained $bytes
    Write-Output 'PASS copy succeeded, deletion failed, both files and failure receipt retained'
} finally {
    if ([IO.File]::Exists($source)) { [IO.File]::SetAttributes($source,[IO.FileAttributes]::Normal) }
    $actual = (Resolve-Path -LiteralPath $other).ProviderPath
    if ($actual -ne $other -or [IO.Path]::GetDirectoryName($actual) -ne $tempRoot -or
        [IO.Path]::GetFileName($actual) -cne "WinCon-volume-$runName" -or
        ((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected volume fixture directory.'
    }
    foreach ($path in $outbound,$retained) {
        if ([IO.File]::Exists($path)) {
            Assert-FileContent $path $bytes
            [IO.File]::Delete($path)
        }
    }
    [IO.Directory]::Delete($actual,$false)
    Write-Output "Removed empty fixture WinCon-volume-$runName"
}
