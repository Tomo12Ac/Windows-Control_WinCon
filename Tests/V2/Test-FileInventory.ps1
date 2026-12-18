#Requires -Version 7.5
# Standalone tests with empty and binary samples only. No live files or backup are read.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/FileInventory.ps1"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$run = Join-Path $root "Work-V2/inventory-test-$([guid]::NewGuid().ToString('N'))"
$name = "試料 [1]$([char]0xe9).bin"
$other = "試料 [1]e$([char]0x301).bin"
$empty = 'empty.txt'
$paths = @((Join-Path $run $name), (Join-Path $run $empty))
$null = New-Item -ItemType Directory -Path $run
try {
    [IO.File]::WriteAllBytes($paths[0], [byte[]](0,255,1))
    [IO.File]::WriteAllBytes($paths[1], [byte[]]@())
    $expected = @(Get-TreeHashes $run)
    $sample = "$name " + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]](0,255,1)))
    $blank = "$empty E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855"
    if (!(Test-SameFileInventory $expected @($sample,$blank)) -or
        !(Test-SameFileInventory $expected @($blank,$sample))) { throw 'Missing sample or order-dependent result.' }
    [IO.File]::WriteAllBytes($paths[0], [byte[]](0,255,2))
    $invalid = [ordered]@{
        changed_bytes = @(Get-TreeHashes $run)
        empty_missing = @($sample)
        extra = @($sample, $blank, "new/$blank")
        duplicate = @($sample, $sample)
        different_directory = @($sample, "other/$blank")
        case_only = @($sample, $blank.Replace('empty','Empty'))
        unicode_spelling = @($sample.Replace($name, $other), $blank)
    }
    foreach ($key in $invalid.Keys) {
        if ((Test-SameFileInventory $expected $invalid[$key]) -or
            (Test-SameFileInventory $invalid[$key] $expected)) { throw "Undetected mismatch: $key" }
    }
} finally {
    foreach ($path in $paths) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($run, $false)
}
'PASS file inventory: two matching orders, seven mismatches in both directions.'
