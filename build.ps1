$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $root "src"
$assetsDir = Join-Path $root "assets"
$distDir = Join-Path $root "dist"
$wvDir = Join-Path $root "vendor\webview2\extracted"

New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

# 1. Generate Warm Forest DualPane Icon (multi-size PNG-in-ICO)
$icoPath = Join-Path $assetsDir "app.ico"
Add-Type -AssemblyName System.Drawing

function New-IconPngBytes([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [float]($size * 0.06)
    $w = [float]($size - $pad * 2)
    $r = [float]($size * 0.20)

    # Rounded square Forest Green background (#00652C)
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $gp.AddArc($pad, $pad, $r * 2, $r * 2, 180, 90)
    $gp.AddArc($pad + $w - $r * 2, $pad, $r * 2, $r * 2, 270, 90)
    $gp.AddArc($pad + $w - $r * 2, $pad + $w - $r * 2, $r * 2, $r * 2, 0, 90)
    $gp.AddArc($pad, $pad + $w - $r * 2, $r * 2, $r * 2, 90, 90)
    $gp.CloseFigure()

    $bgBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0, 101, 44))
    $g.FillPath($bgBrush, $gp)

    # Two warm paper panes inside
    $innerPad = [float]($size * 0.20)
    $gap = [float]([Math]::Max(2, $size * 0.08))
    $paneW = [float](($size - $innerPad * 2 - $gap) / 2.0)
    $paneH = [float]($size - $innerPad * 2)

    $leftBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 249, 250, 247))
    $rightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(235, 211, 255, 213))
    $accentBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 254, 147, 44))

    $g.FillRectangle($leftBrush, $innerPad, $innerPad, $paneW, $paneH)
    $g.FillRectangle($rightBrush, $innerPad + $paneW + $gap, $innerPad, $paneW, $paneH)

    # Subtle transfer accent bar in left pane
    $barH = [float]([Math]::Max(2, $size * 0.09))
    $g.FillRectangle($accentBrush, $innerPad + $paneW * 0.18, $innerPad + $paneH * 0.22, $paneW * 0.64, $barH)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()

    $ms.Dispose()
    $bgBrush.Dispose()
    $leftBrush.Dispose()
    $rightBrush.Dispose()
    $accentBrush.Dispose()
    $gp.Dispose()
    $g.Dispose()
    $bmp.Dispose()
    return ,$bytes
}

$sizes = @(16, 32, 48, 256)
$images = @()
foreach ($s in $sizes) {
    $images += @{ Size = $s; Bytes = (New-IconPngBytes $s) }
}

$icoStream = New-Object System.IO.FileStream($icoPath, [System.IO.FileMode]::Create)
$bw = New-Object System.IO.BinaryWriter($icoStream)
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$images.Count)

$offset = 6 + ($images.Count * 16)
foreach ($img in $images) {
    $dim = if ($img.Size -ge 256) { [byte]0 } else { [byte]$img.Size }
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$img.Bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $img.Bytes.Length
}
foreach ($img in $images) {
    $bw.Write($img.Bytes)
}
$bw.Dispose()
$icoStream.Dispose()
Write-Host "Generated icon: $icoPath"

# 2. Locate compiler & WebView2 binaries
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$wvCore = Join-Path $wvDir "lib\net462\Microsoft.Web.WebView2.Core.dll"
$wvWinForms = Join-Path $wvDir "lib\net462\Microsoft.Web.WebView2.WinForms.dll"
$wvLoader = Join-Path $wvDir "runtimes\win-x64\native\WebView2Loader.dll"
$uiHtml = Join-Path $srcDir "ui\index.html"
$outExe = Join-Path $distDir "DualPaneFinder.exe"

foreach ($f in @($wvCore, $wvWinForms, $wvLoader, $uiHtml)) {
    if (-not (Test-Path $f)) { throw "Missing required build asset: $f" }
}

# 3. Compile standalone x64 WinExe with all resources embedded
$cscArgs = @(
    "/nologo"
    "/target:winexe"
    "/platform:x64"
    "/optimize+"
    "/out:$outExe"
    "/win32icon:$icoPath"
    "/reference:System.dll"
    "/reference:System.Core.dll"
    "/reference:System.IO.Compression.dll"
    "/reference:System.Drawing.dll"
    "/reference:System.Windows.Forms.dll"
    "/reference:System.Web.Extensions.dll"
    "/reference:Microsoft.VisualBasic.dll"
    "/reference:$wvCore"
    "/reference:$wvWinForms"
    "/resource:$uiHtml,DualPaneFinder.index.html"
    "/resource:$wvCore,DualPaneFinder.lib.Microsoft.Web.WebView2.Core.dll"
    "/resource:$wvWinForms,DualPaneFinder.lib.Microsoft.Web.WebView2.WinForms.dll"
    "/resource:$wvLoader,DualPaneFinder.native.WebView2Loader.dll"
    (Join-Path $srcDir "Models.cs")
    (Join-Path $srcDir "IsoWriter.cs")
    (Join-Path $srcDir "FileService.cs")
    (Join-Path $srcDir "SynologyService.cs")
    (Join-Path $srcDir "SynologyLoginForm.cs")
    (Join-Path $srcDir "WifiService.cs")
    (Join-Path $srcDir "MainForm.cs")
    (Join-Path $srcDir "Program.cs")
)

Write-Host "Compiling DualPaneFinder.exe..."
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$fi = Get-Item $outExe
Write-Host ("Build succeeded: {0} ({1:N1} KB)" -f $fi.FullName, ($fi.Length / 1KB))
