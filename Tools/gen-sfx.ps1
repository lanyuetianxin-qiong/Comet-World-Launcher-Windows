# Generates SAO-style UI sound effects (synthesized, no external assets, royalty-free).
# SAO menu sounds are crisp glassy triple-blips: open = rising pi-pi-pi, close = falling.
# Usage: powershell -ExecutionPolicy Bypass -File Tools\gen-sfx.ps1
param(
    [string]$OutDir = (Join-Path $PSScriptRoot "..\Assets\sfx"),
    [int]$Rate = 44100
)

$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Write-Wav {
    param([string]$Path, [double[]]$Samples)

    $bytes = New-Object byte[] ($Samples.Length * 2)
    for ($i = 0; $i -lt $Samples.Length; $i++) {
        $v = [int][Math]::Round([Math]::Max(-1.0, [Math]::Min(1.0, $Samples[$i])) * 31000)
        $bytes[$i * 2]     = ($v -band 0xFF)
        $bytes[$i * 2 + 1] = (($v -shr 8) -band 0xFF)
    }

    $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([Text.Encoding]::ASCII.GetBytes("RIFF"))
    $bw.Write([int](36 + $bytes.Length))
    $bw.Write([Text.Encoding]::ASCII.GetBytes("WAVEfmt "))
    $bw.Write([int]16)
    $bw.Write([int16]1)
    $bw.Write([int16]1)
    $bw.Write([int]$Rate)
    $bw.Write([int]($Rate * 2))
    $bw.Write([int16]2)
    $bw.Write([int16]16)
    $bw.Write([Text.Encoding]::ASCII.GetBytes("data"))
    $bw.Write([int]$bytes.Length)
    $bw.Write($bytes)
    $bw.Close()
    $fs.Close()
}

function New-Tone {
    param([int]$Ms, [scriptblock]$Fn)

    $n = [int]($Rate * $Ms / 1000)
    $out = New-Object double[] $n
    for ($i = 0; $i -lt $n; $i++) {
        $t = $i / $Rate
        $p = $i / $n
        $out[$i] = & $Fn $t $p
    }
    return ,$out
}

# glassy blip: sine + 2nd/3rd harmonic, fast decay
function Blip {
    param([double]$T, [double]$Start, [double]$Freq, [double]$Amp, [double]$Decay)

    if ($T -ge $Start -and $T -lt $Start + 0.11) {
        $lt = $T - $Start
        $env = [Math]::Exp(-$lt * $Decay)
        return $Amp * $env * [Math]::Sin(2 * [Math]::PI * $Freq * $T) +
               $Amp * 0.30 * $env * [Math]::Sin(2 * [Math]::PI * $Freq * 2 * $T) +
               $Amp * 0.14 * $env * [Math]::Sin(2 * [Math]::PI * $Freq * 3 * $T)
    }
    return 0.0
}

# --- open: rising triple blip (pi-pi-pi) ---
$open = New-Tone 340 {
    param($t, $p)
    (Blip $t 0.00 1350 0.30 20) + (Blip $t 0.10 1700 0.32 20) + (Blip $t 0.20 2150 0.34 18)
}
Write-Wav (Join-Path $OutDir "open.wav") $open

# --- close: falling triple blip ---
$close = New-Tone 330 {
    param($t, $p)
    (Blip $t 0.00 2150 0.30 22) + (Blip $t 0.10 1700 0.30 22) + (Blip $t 0.20 1350 0.32 20)
}
Write-Wav (Join-Path $OutDir "close.wav") $close

# --- hover: tiny single blip ---
$hover = New-Tone 40 {
    param($t, $p)
    $env = [Math]::Exp(-$p * 10)
    0.20 * $env * [Math]::Sin(2 * [Math]::PI * 1900 * $t) +
    0.06 * $env * [Math]::Sin(2 * [Math]::PI * 3800 * $t)
}
Write-Wav (Join-Path $OutDir "hover.wav") $hover

# --- select: quick two-tone snap (bi-!) ---
$select = New-Tone 160 {
    param($t, $p)
    (Blip $t 0.00 1600 0.30 16) + (Blip $t 0.05 2400 0.34 14)
}
Write-Wav (Join-Path $OutDir "select.wav") $select

# --- back: short falling blip ---
$back = New-Tone 120 {
    param($t, $p)
    $f = 1100 - 350 * $p
    $env = [Math]::Exp(-$p * 8)
    0.24 * $env * [Math]::Sin(2 * [Math]::PI * $f * $t)
}
Write-Wav (Join-Path $OutDir "back.wav") $back

Get-ChildItem $OutDir | Select-Object Name, Length | Format-Table -AutoSize
