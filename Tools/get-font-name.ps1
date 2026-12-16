# Reads the internal font family/full name(s) from a TTF so we can reference it
# as ms-appx:///Assets/Fonts/X.ttf#Name in WinUI.
function R16($br) { $b = $br.ReadBytes(2); [array]::Reverse($b); [BitConverter]::ToUInt16($b, 0) }
function R32($br) { $b = $br.ReadBytes(4); [array]::Reverse($b); [BitConverter]::ToUInt32($b, 0) }

foreach ($p in $args) {
    $fs = [System.IO.File]::OpenRead($p)
    $br = New-Object System.IO.BinaryReader($fs)

    R32 $br | Out-Null                 # sfnt version
    $n = R16 $br                       # numTables
    R16 $br | Out-Null                 # searchRange
    R16 $br | Out-Null                 # entrySelector
    R16 $br | Out-Null                 # rangeShift

    $off = 0
    for ($i = 0; $i -lt $n; $i++) {
        $tag = R32 $br
        R32 $br | Out-Null              # checksum
        $o = R32 $br                    # offset
        R32 $br | Out-Null              # length
        if ($tag -eq 0x6E616D65) { $off = $o }   # 'name'
    }

    if ($off -eq 0) { Write-Output "$p : no name table"; continue }

    $fs.Position = $off
    R16 $br | Out-Null                 # format
    $cnt = R16 $br
    $strOff = R16 $br

    $res = @{}
    for ($i = 0; $i -lt $cnt; $i++) {
        $plat = R16 $br
        R16 $br | Out-Null              # encodingID
        R16 $br | Out-Null              # languageID
        $nid = R16 $br
        $len = R16 $br
        $o = R16 $br
        if ($nid -in 1, 4, 6 -and -not $res.ContainsKey($nid)) {
            $save = $fs.Position
            $fs.Position = $off + $strOff + $o
            $bytes = $br.ReadBytes($len)
            $text = [Text.Encoding]::BigEndianUnicode.GetString($bytes)
            if ($plat -eq 1) { $text = [Text.Encoding]::UTF8.GetString($bytes) }
            $res[$nid] = $text
            $fs.Position = $save
        }
    }

    $br.Close(); $fs.Close()
    Write-Output ("{0}`n  family(1)={1}`n  full(4)={2}`n  ps(6)={3}" -f (Split-Path $p -Leaf), $res[1], $res[4], $res[6])
}
