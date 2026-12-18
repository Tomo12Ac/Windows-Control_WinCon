# Each entry is a relative name and a fixed-length SHA-256. Preserve exact Unicode
# spelling and case even on volumes where the filesystem treats names as equal.
function Get-TreeHashes([string]$Directory) {
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Recurse -Force -ErrorAction Stop) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
        [IO.Path]::GetRelativePath($Directory, $file.FullName) + ' ' + $hash
    }
}

function Test-SameFileInventory([string[]]$Expected, [string[]]$Actual) {
    if ($null -eq $Expected -or $null -eq $Actual -or $Expected.Length -ne $Actual.Length) { return $false }
    $entries = [Collections.Generic.HashSet[string]]::new($Expected, [StringComparer]::Ordinal)
    return $entries.Count -eq $Expected.Length -and $entries.SetEquals($Actual)
}
