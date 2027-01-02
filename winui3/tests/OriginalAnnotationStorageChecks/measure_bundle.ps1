# Memory-only fixture. Exercise the installed Brotli implementation, without building or starting Yomori.
$ErrorActionPreference = 'Stop'
$limit = 512 * 1024
$count = 0
py -3.11 -B -X utf8 (Join-Path $PSScriptRoot 'test_annotation_storage.py') --size-fixtures | ForEach-Object {
    $row = $_ | ConvertFrom-Json
    $bytes = [Convert]::FromBase64String($row.body)
    $buffer = [IO.MemoryStream]::new()
    try {
        $writer = [IO.Compression.BrotliStream]::new($buffer, [IO.Compression.CompressionLevel]::Fastest, $true)
        try { $writer.Write($bytes, 0, $bytes.Length) } finally { $writer.Dispose() }
        $accepted = $buffer.Length -le $limit
        $expected = !$row.noise -or $row.side -eq 400
        if ($accepted -ne $expected) { throw 'Unexpected fixture size' }
        Write-Output "edge=$($row.side) noise=$($row.noise) png=$($row.png) json=$($bytes.Length) brotli=$($buffer.Length) accepted=$accepted"
        $count++
    } finally { $buffer.Dispose() }
}
if ($LASTEXITCODE -ne 0 -or $count -ne 4) { throw 'Incomplete sample set' }
