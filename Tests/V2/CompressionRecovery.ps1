# Called after the disposable host crash in Lifecycle.ps1. Only use its private Temp.
if ($Suite -ne 'Lifecycle' -or $server -or $action -ne 'crash' -or $temp -ne "$runRoot\Bin-V2\Work\Temp" -or
    $scratch.Count -ne 1 -or [IO.Path]::GetDirectoryName($scratch[0]) -ne $temp -or
    [IO.Path]::GetFileName($scratch[0]) -cnotmatch '^archive-[a-f0-9]{32}$' -or
    ((Get-Item -LiteralPath $scratch[0]).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Expected one owned crash directory from Test-Files.ps1 -Suite Lifecycle.'
}
$ownedDir = $scratch[0]
$stamp = '.wincon-compress-v1-' + [IO.Path]::GetFileName($ownedDir).Substring(8)
$marker = Join-Path $ownedDir $stamp
$output = [IO.Directory]::GetFiles($ownedDir,'*.7z') | Select-Object -First 1
if (!$output -or [IO.Path]::GetFileName($output) -cnotmatch '^[a-f0-9]{32}\.7z$') { throw 'Expected a per-job output name.' }
$members = [IO.Path]::ChangeExtension($output,'.txt')
if (![IO.File]::Exists($marker) -or ![IO.File]::Exists($members) -or ![IO.File]::Exists($output)) {
    throw 'Missing compression lease, manifest or partial output.'
}
function Get-ScratchHashes([string]$Directory) {
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Force | Sort-Object Name) {
        $file.Name + ' ' + (Get-FileHash -LiteralPath $file.FullName).Hash
    }
}
function Invoke-RecoveryStartup {
    try {
        Start-FileHost
        $null = Get-FileReply "/job/$($active.id)" 404
        Assert-FileContent $samplePath $sampleData
        if (Test-Path -LiteralPath $active.archive) { throw 'Recovery published an interrupted archive.' }
    } finally { Stop-FileHost }
}
$baseline = @(Get-ScratchHashes $ownedDir)
$old = [IO.Directory]::CreateDirectory("$temp\archive-$([guid]::NewGuid().ToString('N'))").FullName
$copy = [IO.Directory]::CreateDirectory("$temp\archive-$([guid]::NewGuid().ToString('N'))").FullName
[IO.File]::WriteAllText("$old\members.txt",'unmarked')
# Match even the directory name in the marker. The OS file ID must still disagree.
$copyText = [IO.File]::ReadAllText($marker).Replace([IO.Path]::GetFileName($ownedDir),[IO.Path]::GetFileName($copy))
$copyStamp = '.wincon-compress-v1-' + [IO.Path]::GetFileName($copy).Substring(8)
[IO.File]::WriteAllText("$copy\$copyStamp",$copyText)
$otherHashes = @(Get-ScratchHashes $old; Get-ScratchHashes $copy)
foreach ($file in $marker,$members,$output) {
    $held = [IO.File]::Open($file,'Open','Read','None')
    try { Invoke-RecoveryStartup } finally { $held.Dispose() }
    if (Compare-Object $baseline @(Get-ScratchHashes $ownedDir)) { throw 'Recovery touched an in-use compression directory.' }
}
foreach ($file in $members,$output) {
    # Keep the real file outside the scanned directory. Substitute another file
    # with identical bytes and timestamps but a different OS file ID.
    $duplicate = Join-Path $base ([guid]::NewGuid().ToString('N'))
    $backup = Join-Path $base ([guid]::NewGuid().ToString('N'))
    [IO.File]::Copy($file,$duplicate)
    [IO.File]::Replace($duplicate,$file,$backup)
    try {
        Invoke-RecoveryStartup
        if (Compare-Object $baseline @(Get-ScratchHashes $ownedDir)) { throw 'Recovery removed a substituted file.' }
    } finally {
        if ([IO.File]::Exists($file)) { [IO.File]::Replace($backup,$file,$duplicate) }
    }
}
$extra = Join-Path $ownedDir 'unrelated.txt'
[IO.File]::WriteAllText($extra,'keep')
Invoke-RecoveryStartup
if ([IO.File]::ReadAllText($extra) -cne 'keep') { throw 'Unexpected entry was removed.' }
Remove-Item -LiteralPath $extra
if (Compare-Object $baseline @(Get-ScratchHashes $ownedDir)) { throw 'Unexpected entry did not stop recovery.' }
$link = Join-Path $temp "archive-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Junction -Path $link -Target $old
try {
    Invoke-RecoveryStartup
    if (Test-Path -LiteralPath $ownedDir) { throw 'Identified compression scratch was not recovered.' }
    if (Compare-Object $otherHashes @(Get-ScratchHashes $old; Get-ScratchHashes $copy)) { throw 'Unowned files changed.' }
} finally {
    $item = Get-Item -LiteralPath $link -Force
    if ($item.LinkType -ne 'Junction' -or $item.LinkTarget -ne $old) { throw 'Unexpected recovery test junction.' }
    [IO.Directory]::Delete($link,$false)
}
Write-Output 'PASS startup recovery after crash, locks and substituted file IDs retained, unknown files, older scratch, copied marker and junction untouched'
