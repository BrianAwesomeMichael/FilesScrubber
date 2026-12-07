<#
  Builds FilesScrubber.exe (tray app), adds it to the Start Menu, starts it with Windows, and launches it.
  Run with -Remove to take the Start Menu entry and auto-start away again.
#>
param([switch]$Remove)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$exe = Join-Path $Root 'FilesScrubber.exe'
$ico = Join-Path $Root 'lib\app.ico'
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'FilesScrubber.lnk'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

Get-Process FilesScrubber -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
if ($Remove) {
    Remove-Item -LiteralPath $startMenu -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runKey -Name FilesScrubber -ErrorAction SilentlyContinue
    Write-Host 'FilesScrubber app removed from the Start Menu and startup.' -ForegroundColor Green
    return
}

# ---------- icon: gradient tile with treemap blocks ----------
Add-Type -AssemblyName System.Drawing
function New-IconPng([int]$s) {
    $bmp = New-Object Drawing.Bitmap $s, $s
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.Clear([Drawing.Color]::Transparent)
    $r = [Math]::Max(2, [int]($s * 0.22)); $d = $r * 2
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($s - $d - 1, 0, $d, $d, 270, 90)
    $path.AddArc($s - $d - 1, $s - $d - 1, $d, $d, 0, 90); $path.AddArc(0, $s - $d - 1, $d, $d, 90, 90); $path.CloseFigure()
    $brush = New-Object Drawing.Drawing2D.LinearGradientBrush((New-Object Drawing.Point 0, 0), (New-Object Drawing.Point $s, $s), [Drawing.Color]::FromArgb(255, 139, 108, 255), [Drawing.Color]::FromArgb(255, 34, 211, 238))
    $g.FillPath($brush, $path)
    # treemap blocks
    $p = [Math]::Max(2, [int]($s * 0.17)); $gap = [Math]::Max(1, [int]($s * 0.05)); $in = $s - 2 * $p
    $w1 = [int](($in - $gap) * 0.58); $h2 = [int](($in - $gap) * 0.55)
    $white = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(245, 255, 255, 255))
    $soft = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(170, 255, 255, 255))
    $g.FillRectangle($white, $p, $p, $w1, $in)
    $x2 = $p + $w1 + $gap; $w2 = $in - $w1 - $gap
    $g.FillRectangle($soft, $x2, $p, $w2, $h2)
    $y3 = $p + $h2 + $gap; $h3 = $in - $h2 - $gap; $w3 = [int](($w2 - $gap) / 2)
    $g.FillRectangle($white, $x2, $y3, $w3, $h3)
    $g.FillRectangle($soft, $x2 + $w3 + $gap, $y3, $w2 - $w3 - $gap, $h3)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pngs = foreach ($s in $sizes) { , (New-IconPng $s) }
$fs = [IO.File]::Create($ico); $bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$b); $bw.Write([byte]$b); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()

# ---------- compile ----------
$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
$out = & $csc /nologo /target:winexe /optimize+ "/out:$exe" "/win32icon:$ico" /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $Root 'lib\Tray.cs') 2>&1
if ($LASTEXITCODE -ne 0) { $out; throw 'Build failed' }

# ---------- Start Menu + startup ----------
$sh = New-Object -ComObject WScript.Shell
$lnk = $sh.CreateShortcut($startMenu)
$lnk.TargetPath = $exe; $lnk.Arguments = '/open'; $lnk.WorkingDirectory = $Root
$lnk.IconLocation = "$exe,0"; $lnk.Description = 'See what is eating your disk space'
$lnk.Save()
Set-ItemProperty -Path $runKey -Name FilesScrubber -Value "`"$exe`""

Start-Process $exe
Write-Host ''
Write-Host '  FilesScrubber is installed:' -ForegroundColor Green
Write-Host '   - Start Menu: search "FilesScrubber"'
Write-Host '   - Tray: the icon by the clock (click ^ if it is hidden)'
Write-Host '   - Starts with Windows'
