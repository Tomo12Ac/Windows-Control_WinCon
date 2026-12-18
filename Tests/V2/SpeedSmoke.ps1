# Dot-sourced by Test-Screen.ps1 -SpeedSmoke on the synthetic stage 8 host.
if (!$SpeedSmoke -or !$http -or !$stage) { throw 'Use Test-Screen.ps1 -SpeedSmoke' }
function Get-FixtureConnection {
    $connections = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpConnections() |
        Where-Object { $_.RemoteEndPoint.Port -eq 18767 -and $_.RemoteEndPoint.Address.Equals($listener[0].Address) -and
            $_.State -eq [Net.NetworkInformation.TcpState]::Established })
    if ($connections.Count -ne 1) { throw 'Expected one established fixture connection' }
    return $connections[0].LocalEndPoint.Port
}
$clientPort = Get-FixtureConnection
$base = [IO.Directory]::CreateDirectory("$stage\Work\Stage7Fixture")
if ($base.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked fixture directory' }
$folder = Join-Path $base.FullName ([guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $folder -ErrorAction Stop
$owned = [Collections.Generic.List[string]]::new()
try {
    $list = @{ op='list'; path=$folder }
    $empty = (Invoke-FixtureReply ($list + @{offset=0;limit=1}) 200 '/file').data
    if ($empty.count -ne 0 -or $empty.entries.Length -ne 0 -or $empty.has_more -or
        $null -ne $empty.next_offset) { throw 'Invalid empty page' }
    foreach ($i in 99..0) {
        $path = Join-Path $folder ('item-{0:D3}.txt' -f $i)
        [IO.File]::WriteAllText($path, 'sample')
        $owned.Add($path)
    }
    $fullBytes = $pageBytes = 0
    $full = (Invoke-FixtureReply $list 200 '/file' ([ref]$fullBytes)).data
    $first = (Invoke-FixtureReply ($list + @{offset=0;limit=10}) 200 '/file' ([ref]$pageBytes)).data
    if ($full.entries.Length -ne 100 -or $full.PSObject.Properties['offset'] -or $full.PSObject.Properties['has_more'] -or
        $first.offset -ne 0 -or $first.limit -ne 10 -or $first.count -ne 10 -or !$first.has_more -or
        $first.next_offset -ne 10 -or $first.entries.Length -ne 10 -or $pageBytes -ge $fullBytes) {
        throw 'Incompatible full list or first page'
    }
    $next = (Invoke-FixtureReply ($list + @{offset=$first.next_offset;limit=90}) 200 '/file').data
    $joined = $first.entries + $next.entries
    if ($joined.Length -ne 100 -or $next.has_more -or $null -ne $next.next_offset) { throw 'Invalid final page' }
    for ($i=0; $i -lt 100; $i++) {
        if ($joined[$i].name -cne ('item-{0:D3}.txt' -f $i) -or $joined[$i].path -cne $full.entries[$i].path) {
            throw "Order mismatch at $i"
        }
    }
    if ((Get-FixtureConnection) -ne $clientPort) { throw 'HTTP connection changed' }
    Write-Output "PASS persistent HTTP, 100 entries $fullBytes bytes, first 10 $pageBytes bytes, same paths and order"
    $batch = (Invoke-FixtureReply @{op='batch';items=@(($list + @{offset=97;limit=10}))} 200 '/file').data
    $last = $batch.results[0].data
    if ($last.count -ne 3 -or $last.entries[0].name -ne 'item-097.txt' -or $last.has_more -or
        $null -ne $last.next_offset) { throw 'Invalid partial batch page' }
    foreach ($offset in 100,2147483647) {
        $endPage = (Invoke-FixtureReply ($list + @{offset=$offset;limit=1000}) 200 '/file').data
        if ($endPage.count -ne 0 -or $endPage.entries.Length -ne 0 -or $endPage.has_more -or
            $null -ne $endPage.next_offset) { throw 'Invalid end page' }
    }
    foreach ($bad in @{offset=0},@{limit=1},@{offset=-1;limit=1},@{offset=0;limit=0},
        @{offset=0;limit=1001},@{offset=2147483648;limit=1},@{offset=0;limit='1'},@{offset=1.5;limit=1}) {
        $failure = Invoke-FixtureReply ($list + $bad) 400 '/file'
        if ($failure.error.code -ne 'invalid_request') { throw 'Invalid page accepted' }
    }
    Write-Output 'PASS empty, partial batch, end, Int32 boundary, eight invalid pages'
} finally {
    foreach ($path in $owned) { [IO.File]::Delete($path) }
    [IO.Directory]::Delete($folder)
}
