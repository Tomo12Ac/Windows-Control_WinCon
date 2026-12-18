# Match the required features of this test, allowing unrelated extensions.
function Test-Stage9Health($Data, [string[]]$Required, $Before = $null) {
    if ($Data.version -isnot [string] -or $Data.version -cne '2.0.0' -or
        ($Data.api_version -isnot [int] -and $Data.api_version -isnot [long]) -or $Data.api_version -ne 1 -or
        $Data.capabilities -isnot [array] -or !$Data.capabilities.Count) { return $false }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Data.capabilities) {
        if ($name -isnot [string] -or [string]::IsNullOrWhiteSpace($name) -or !$seen.Add($name)) {
            return $false
        }
    }
    foreach ($name in $Required) { if (!$seen.Contains($name)) { return $false } }
    if ($PSBoundParameters.ContainsKey('Before')) {
        # A reconnect in the same process must preserve the entire set, in any order.
        return ($null -ne $Before -and (Test-Stage9Health $Before $Required) -and
            $seen.SetEquals([string[]]$Before.capabilities))
    }
    return $true
}
