# Repack the individually tuned Windows icon frames in their native dimensions.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$directory = Join-Path $root 'assets/icons/windows'
$frames = Join-Path $root 'assets/icons/frames'
$sizes = @(16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256)

function Save-ChangedFile([string]$Path, [byte[]]$Bytes) {
    if ([IO.File]::Exists($Path) -and
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -ceq [Convert]::ToBase64String($Bytes)) { return }
    $parent = [IO.Path]::GetDirectoryName($Path)
    [void][IO.Directory]::CreateDirectory($parent)
    $temp = Join-Path $parent ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllBytes($temp, $Bytes)
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temp, $Path) }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    $images = [ordered]@{}
    foreach ($size in $sizes) {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $frames "$size.png"))
        $expected = '00-00-{0:X2}-{1:X2}' -f ($size -shr 8), ($size -band 255)
        if ($bytes.Length -lt 33 -or [BitConverter]::ToString($bytes, 0, 8) -ne '89-50-4E-47-0D-0A-1A-0A' -or
            [BitConverter]::ToString($bytes, 16, 4) -ne $expected -or [BitConverter]::ToString($bytes, 20, 4) -ne $expected) {
            throw "Invalid $size px PNG frame."
        }
        $images[[string]$size] = $bytes
        $dimension = [byte]($size -band 255)
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($bytes in $images.Values) { $writer.Write([byte[]]$bytes) }
    $writer.Flush()
    Save-ChangedFile (Join-Path $directory 'app.ico') $stream.ToArray()
    Save-ChangedFile (Join-Path $root 'assets/icons/windows/app.png') $images['256']
} finally {
    $writer.Dispose()
    $stream.Dispose()
}
Write-Output "Packed $($sizes.Count) Windows icon frames."

