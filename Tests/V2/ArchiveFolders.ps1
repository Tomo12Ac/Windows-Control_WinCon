# Only disposable data and the private file fixture. No host restart or desktop interaction.
if (!$server -or $base -ne "$stage\Work\Stage7Fixture" -or $server.MainModule.FileName -ne "$stage\Bin\WinCon.exe") {
    throw 'Use Test-Files.ps1 -Suite ArchiveFolders'
}
$rootDir = [IO.Directory]::CreateDirectory("$base\archive-folders").FullName
$tree = [IO.Directory]::CreateDirectory("$rootDir\組").FullName
$empty = [IO.Directory]::CreateDirectory("$tree\空 欄").FullName
$excluded = [IO.Directory]::CreateDirectory("$empty\skip").FullName
$other = [IO.Directory]::CreateDirectory("$rootDir\other").FullName
$linkOnly = [IO.Directory]::CreateDirectory("$tree\links").FullName
[void][IO.Directory]::CreateDirectory("$tree\ordinary")
$payload = [Text.Encoding]::UTF8.GetBytes(('visible' * 1024))
[IO.File]::WriteAllBytes("$tree\keep.txt", $payload)
[IO.File]::WriteAllText("$excluded\private.txt", 'excluded')
[IO.File]::WriteAllText("$other\outside.txt", 'outside')
$seed = [IO.Directory]::CreateDirectory("$rootDir\seed\組\空 欄\skip").FullName
[IO.File]::WriteAllText("$seed\private.txt", 'previous')
[IO.File]::SetLastWriteTimeUtc("$seed\private.txt", [DateTime]::UtcNow.AddDays(-1))
$link = "$linkOnly\alias"
$null = New-Item -ItemType Junction -Path $link -Target $other
try {
    foreach ($format in '7z','zip','tar','wim') {
        foreach ($solo in $true,$false) {
            $source = if ($solo) { $empty } else { $tree }
            $archive = "$rootDir\set-$solo.$format"
            $restore = "$rootDir\result-$solo-$format"
            $request = @{op='compress';path=$source;format=$format;destination=$archive;archive_test=$true;
                delete_source=$true;delete_verification='full'}
            if ($format -eq 'wim') { $request.method = 'copy'; $request.level = 0 }
            $data = (Wait-FileJob (Start-FileJob $request)).result
            if (!$data.partial -or $data.skipped.excluded -ne 1 -or $data.skipped.links -ne [int](!$solo) -or
                $data.source_deleted -ne $false -or $data.deleted_count -ne 0 -or $data.delete_reason -ne 'skipped_entries' -or
                $data.files_processed -ne [int](!$solo) -or $data.cleanup_incomplete) { throw "$format partial archive summary." }
            if (!$solo) {
                $updated = (Wait-FileJob (Start-FileJob ($request + @{conflict='update'}))).result
                if (!$updated.partial -or $updated.source_deleted -ne $false -or $updated.skipped.excluded -ne 1 -or
                    $updated.skipped.links -ne 1 -or $updated.delete_reason -ne 'skipped_entries') {
                    throw "$format update lost filtering or original retention."
                }
                if ($format -eq 'wim' -and [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($archive)).IndexOf(
                    [Text.Encoding]::ASCII.GetString($payload), [StringComparison]::Ordinal) -lt 0) {
                    throw 'WIM copy method did not store the test bytes verbatim.'
                }
            }
            $result = (Wait-FileJob (Start-FileJob @{op='extract';path=$archive;destination=$restore})).result
            $restoredRoot = if ($solo) { $restore } else { "$restore\組" }
            if ($result.files_processed -ne [int](!$solo) -or
                ![IO.Directory]::Exists("$restoredRoot\空 欄") -or [IO.Directory]::GetFileSystemEntries("$restoredRoot\空 欄").Length -or
                @(Get-ChildItem -LiteralPath $restore -Force -Recurse).Count -ne ($solo ? 1 : 5)) {
                throw "$format missing directory or unexpected output after filtering (single=$solo)."
            }
            if (!$solo) {
                Assert-FileContent "$restoredRoot\keep.txt" $payload
                foreach ($dir in 'links','ordinary') {
                    if (![IO.Directory]::Exists("$restoredRoot\$dir") -or [IO.Directory]::GetFileSystemEntries("$restoredRoot\$dir").Length) {
                        throw "$format changed $dir."
                    }
                }
            }
            Assert-FileContent "$tree\keep.txt" $payload
            if ([IO.File]::ReadAllText("$excluded\private.txt") -cne 'excluded' -or
                [IO.File]::ReadAllText("$other\outside.txt") -cne 'outside' -or
                @(Get-ChildItem -LiteralPath "$stage\Work\Temp" -Force -Filter 'archive-*').Count) {
                throw "$format source retention or cleanup failed."
            }
        }
        # Absolute mode affects storage only. Never restore absolute paths.
        $absolute = "$rootDir\absolute.$format"
        $stored = (Wait-FileJob (Start-FileJob @{op='compress';path=$tree;format=$format;destination=$absolute;
            path_mode='absolute';archive_test=$true})).result
        if ($stored.files_processed -ne 1 -or $stored.skipped.excluded -ne 1 -or $stored.skipped.links -ne 1) {
            throw "$format absolute selection differs."
        }
        $notRestored = "$rootDir\forbidden-$format"
        $blocked = Wait-FileJob (Start-FileJob @{op='extract';path=$absolute;destination=$notRestored}) 'failed'
        if ($blocked.error.code -ne 'forbidden' -or (Test-Path -LiteralPath $notRestored)) {
            throw "$format absolute output must remain blocked."
        }
        # Updating must neither remove an old member nor replace it with a newly excluded source.
        $prior = "$rootDir\previous.$format"
        $null = Wait-FileJob (Start-FileJob @{op='compress';path="$rootDir\seed\組";format=$format;destination=$prior})
        $null = Wait-FileJob (Start-FileJob @{op='compress';path=$tree;format=$format;destination=$prior;conflict='update'})
        $check = "$rootDir\prior-$format"
        $null = Wait-FileJob (Start-FileJob @{op='extract';path=$prior;destination=$check})
        if ([IO.File]::ReadAllText("$check\組\空 欄\skip\private.txt") -cne 'previous') {
            throw "$format changed a previously stored name during update."
        }
        Assert-FileContent "$check\組\keep.txt" $payload
        Write-Output "PASS $format filtered root and nested directories, update, skipped counts, no excluded contents, originals retained, absolute mode"
    }
} finally {
    $item = Get-Item -LiteralPath $link -Force
    if ($item.LinkType -ne 'Junction' -or $item.LinkTarget -ne $other) { throw 'Unexpected archive fixture junction.' }
    [IO.Directory]::Delete($link, $false)
}
