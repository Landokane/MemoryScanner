param([Parameter(Mandatory, Position=0)][string]$ResultsCsv)

$changed = 0
Import-Csv -LiteralPath $ResultsCsv | ForEach-Object {
    if ($_.Previous -ne '' -and $_.Previous -ne $_.Current) {
        $changed++
        if ($changed -le 5) {
            $offset = if ($_.'Module Offset') { $_.'Module Offset' } else { $_.'File Offset' }
            "$offset changed from $($_.Previous) to $($_.Current)"
        }
    }
}
"Changed matches: $changed"
