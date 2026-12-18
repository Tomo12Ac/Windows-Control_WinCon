# Synthetic window data only. The real worker process, HTTP route and filter are used.
if (!$UiSmoke -or !$http -or !$stage) { throw 'Use Test-Screen.ps1 -UiSmoke' }
if ('ui' -notin $health.data.capabilities) { throw 'Missing UI capability' }
$allBytes = $filteredBytes = 0
$all = (Invoke-FixtureReply @{Pid=101;legacy_extra='unused'} 200 '/ui' ([ref]$allBytes)).data
if ($all.count -ne 6 -or $all.truncated -or $all.PSObject.Properties['matched_count'] -or
    $all.PSObject.Properties['scanned_count'] -or $all.elements[0].PSObject.Properties['matched'] -or
    $all.layout_fingerprint -ne $layout.data.layout_fingerprint -or $all.windows[0].pid -ne 101) {
    throw 'Unexpected unfiltered shape or coordinates'
}
$matched = (Invoke-FixtureReply @{title='EDITOR A';filter=@{text='保存';role='button';clickable=$true}} 200 '/ui' ([ref]$filteredBytes)).data
$group = $matched.elements[0].children[0]
if ($matched.count -ne 4 -or $matched.matched_count -ne 2 -or $matched.scanned_count -ne 6 -or
    $matched.elements[0].matched -ne $false -or $matched.elements[0].children.Length -ne 1 -or
    $group.matched -ne $false -or $group.children.Length -ne 2 -or $group.children[0].matched -ne $true -or
    $group.children[1].matched -ne $true -or $group.children[0].text -cne '保存' -or
    $group.children[1].text -cne '名前を付けて保存' -or $group.children[1].bounds.x -ne 20 -or
    $matched.layout_fingerprint -ne $all.layout_fingerprint -or $filteredBytes -ge $allBytes) {
    throw 'Invalid ancestor, order, coordinates, payload size or filter counts'
}
Write-Output "PASS full UI $allBytes bytes, filtered $filteredBytes bytes, six scanned, two matches, two ancestors"
$parent = (Invoke-FixtureReply @{pid=101;filter=@{role='Group';clickable=$false}} 200 '/ui').data
if ($parent.count -ne 2 -or $parent.matched_count -ne 1 -or $parent.elements[0].children[0].children.Length -ne 0) {
    throw 'Matched parent should not include unrelated descendants'
}
foreach ($target in 101,102) {
    $none = (Invoke-FixtureReply @{pid=$target;filter=@{role='But'}} 200 '/ui').data
    if ($none.truncated -ne ($target -eq 102) -or $none.count -ne 0 -or $none.matched_count -ne 0 -or
        $none.elements.Length -ne 0 -or $none.windows[0].pid -ne $target -or $none.scanned_count -ne 6) {
        throw 'Empty match lost target or truncation state'
    }
}
$ambiguous = Invoke-FixtureReply @{title='editor';filter=@{text='保存'}} 400 '/ui'
if ($ambiguous.data.candidates.Length -ne 2) { throw 'Ambiguous title lost candidates' }
$null = Invoke-FixtureReply @{pid=104} 404 '/ui'
$deep = (Invoke-FixtureReply @{pid=103;filter=@{text='保存'}} 200 '/ui').data
if ($deep.count -ne 33 -or $deep.scanned_count -ne 33 -or $deep.matched_count -ne 1) {
    throw 'Nested UI result lost nodes in worker or HTTP serialization'
}
Write-Output 'PASS 32 levels of ancestors across worker and HTTP serialization'
foreach ($bad in @{},@{pid=0},@{pid=101;title='A'},@{pid=101;filter=$null},@{pid=101;filter=@{}},
    @{pid=101;filter=@{text=' '}},@{pid=101;filter=@{role=1}},@{pid=101;filter=@{clickable='true'}},
    @{pid=101;filter=@{unknown=1}}) {
    if ((Invoke-FixtureReply $bad 400 '/ui').error.code -ne 'invalid_request') { throw 'Malformed UI filter' }
}
$raw = [Net.Http.StringContent]::new('{"pid":101,"filter":{"role":"Button","role":"Text"}}',[Text.Encoding]::UTF8,'application/json')
try {
    $reply = $http.PostAsync('/ui',$raw).GetAwaiter().GetResult()
    try { if ([int]$reply.StatusCode -ne 400) { throw 'Duplicate filter accepted' } }
    finally { $reply.Dispose() }
} finally { $raw.Dispose() }
Write-Output 'PASS parent-only, no matches, truncation, duplicate key, ambiguity, missing target, invalid conditions'

$provider = Invoke-FixtureReply @{pid=106;filter=@{role='Button'}} 504 '/ui'
if ($provider.error.code -ne 'timeout' -or $provider.error.retryable -ne $true -or
    $provider.data.truncated -ne $true -or $provider.data.count -ne 3) {
    throw 'Provider timeout lost progress or retry policy'
}
Write-Output 'PASS provider timeout after three elements, HTTP 504 and retryable'
$wait = [Diagnostics.Stopwatch]::StartNew()
$stalled = Invoke-FixtureReply @{pid=105;filter=@{role='Button'}} 504 '/ui'
$wait.Stop()
if ($stalled.error.code -ne 'timeout' -or $stalled.data.truncated -ne $true -or $stalled.data.count -ne 0) {
    throw 'Missing partial result metadata after UI timeout'
}
$recovered = (Invoke-FixtureReply @{pid=101;filter=@{text='保存';role='Button'}} 200 '/ui').data
if ($recovered.truncated -or $recovered.scanned_count -ne 6 -or $recovered.matched_count -ne 2) {
    throw 'UI worker did not recover from the stalled provider'
}
Write-Output "PASS UI timeout after $($wait.ElapsedMilliseconds) ms, truncated=true count=0, fresh query succeeded"
