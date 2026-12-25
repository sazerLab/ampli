# Compila Ampli.exe con el compilador de C# que ya trae Windows. No necesita instalar nada.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src = Join-Path $root 'src'
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $fw 'WPF'
$icon = Join-Path $src 'ampli.ico'
$out = Join-Path $root 'Ampli.exe'

function New-AmpliIcon([string]$path) {
    Add-Type -AssemblyName System.Drawing
    $images = @()
    foreach ($size in 16, 20, 24, 32, 48, 64, 128, 256) {
        $bmp = New-Object System.Drawing.Bitmap $size, $size
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $s = $size / 256.0
        # Fondo redondeado
        $r = 60 * $s; $d = $r * 2; $m = $size
        $path2 = New-Object System.Drawing.Drawing2D.GraphicsPath
        $path2.AddArc(0, 0, $d, $d, 180, 90); $path2.AddArc($m - $d, 0, $d, $d, 270, 90)
        $path2.AddArc($m - $d, $m - $d, $d, $d, 0, 90); $path2.AddArc(0, $m - $d, $d, $d, 90, 90); $path2.CloseFigure()
        $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x1F, 0x23, 0x30))), $path2)
        # Arco del dial: menta, ámbar y coral
        $w = 30 * $s; $a = 44 * $s; $b = 168 * $s; $top = 50 * $s
        $colors = @(@(0x57, 0xE0, 0xB5), @(0xFF, 0xC2, 0x47), @(0xFF, 0x6B, 0x57))
        for ($i = 0; $i -lt 3; $i++) {
            $c = $colors[$i]
            $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb($c[0], $c[1], $c[2])), $w
            $g.DrawArc($pen, $a, $top, $b, $b, 140 + $i * 90, 80)
        }
        # Aguja
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(0xEE, 0xF0, 0xF7)), (26 * $s)
        $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
        $g.DrawLine($pen, 128 * $s, 134 * $s, 164 * $s, 98 * $s)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $images += , @($size, $ms.ToArray())
        $bmp.Dispose()
    }
    $fs = [System.IO.File]::Create($path)
    $bw = New-Object System.IO.BinaryWriter $fs
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($im in $images) {
        $dim = if ($im[0] -ge 256) { 0 } else { $im[0] }
        $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$im[1].Length); $bw.Write([uint32]$offset)
        $offset += $im[1].Length
    }
    foreach ($im in $images) { $bw.Write([byte[]]$im[1]) }
    $bw.Close()
}

if (-not (Test-Path $icon)) { New-AmpliIcon $icon }

$refs = 'PresentationFramework.dll', 'PresentationCore.dll', 'WindowsBase.dll', 'UIAutomationProvider.dll', 'UIAutomationTypes.dll' | ForEach-Object { "/reference:$(Join-Path $wpf $_)" }
$refs += "/reference:$(Join-Path $fw 'System.Xaml.dll')"
$sources = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }

& (Join-Path $fw 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ /unsafe /codepage:65001 /warn:4 "/out:$out" `
    "/win32icon:$icon" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    "/resource:$(Join-Path $src 'MainWindow.xaml'),MainWindow.xaml" "/resource:$icon,ampli.ico" $refs $sources
if ($LASTEXITCODE -ne 0) { throw 'La compilación ha fallado.' }
Get-Item $out | Select-Object Name, Length, LastWriteTime
