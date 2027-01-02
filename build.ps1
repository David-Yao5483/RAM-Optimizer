[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(ParameterSetName = 'Build')][switch]$Test,
    [Parameter(ParameterSetName = 'Build')][switch]$NoPublish,
    [Parameter(ParameterSetName = 'Clean', Mandatory)][switch]$Clean
)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    if ($Clean) {
        # Older checkouts may contain unrelated projects under build. Never delete the tree.
        $folders = 'build', 'build\test-data', 'build\previews'
        foreach ($folder in $folders) {
            if (Test-Path -LiteralPath $folder) {
                $item = Get-Item -LiteralPath $folder -Force
                if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Refusing to clean linked or invalid directory: $folder"
                }
            }
        }
        $outputs = @('build\app.ico', 'build\notification.png', 'build\test-data\notification.png',
                     'build\Checks.exe', 'build\RAMOptimizer.exe',
                     'build\test-data\preferences.txt', 'build\test-data\history.txt')
        if (Test-Path -LiteralPath 'build\previews') {
            $outputs += Get-ChildItem -LiteralPath 'build\previews' -File -Filter '*.png' |
                Select-Object -ExpandProperty FullName
        }
        foreach ($path in $outputs) {
            if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
        }
        return
    }

    $framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
    $compiler = "$framework\csc.exe"
    if (!(Test-Path -LiteralPath $compiler)) { throw "64-bit .NET Framework 4.8 is required." }
    New-Item -ItemType Directory -Path build -Force | Out-Null

    # Render the application mark into a multi-resolution Windows icon.
    Add-Type -AssemblyName System.Drawing
    $images = foreach ($size in 16,24,32,48,64,128,256) {
        $bitmap = New-Object System.Drawing.Bitmap($size,$size)
        $pen = New-Object System.Drawing.Pen([Drawing.Color]::White,1.65)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $stream = New-Object IO.MemoryStream
        $bg = New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml('#006B57'))
        $spark = New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml('#ABF4C9'))
        try {
            $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $graphics.ScaleTransform(($size / 32.0),($size / 32.0))
            $graphics.FillRectangle($bg,0,10,32,12)
            $graphics.FillRectangle($bg,10,0,12,32)
            foreach ($x in 0,12) { foreach ($y in 0,12) { $graphics.FillEllipse($bg,$x,$y,20,20) } }
            $pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
            foreach ($segment in @('17 9 8 9','8 9 8 23','8 23 23 23','23 23 23 16','12 6 12 9','12 23 12 26','18 23 18 26','5 13 8 13','5 19 8 19','23 19 26 19','12 14 12 19','12 19 17 19')) {
                $v = [int[]]($segment.Split(' '))
                $graphics.DrawLine($pen,$v[0],$v[1],$v[2],$v[3])
            }
            $graphics.FillPolygon($spark,[Drawing.Point[]]@('22,5','24,8','27,10','24,12','22,15','20,12','17,10','20,8'))
            $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
            [pscustomobject]@{ size = $size; data = $stream.ToArray() }
        } finally { $bitmap.Dispose(); $pen.Dispose(); $graphics.Dispose(); $stream.Dispose(); $bg.Dispose(); $spark.Dispose() }
    }
    # Use the same vector drawing at 256 px for the desktop notification logo.
    [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'build\notification.png'), $images[-1].data)
    $writer = New-Object IO.BinaryWriter([IO.File]::Create((Join-Path $PSScriptRoot 'build\app.ico')))
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
        $offset = 6 + 16 * $images.Count
        foreach ($image in $images) {
            $writer.Write([byte]($image.size % 256)); $writer.Write([byte]($image.size % 256))
            $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
            $writer.Write([int]$image.data.Length); $writer.Write([int]$offset)
            $offset += $image.data.Length
        }
        foreach ($image in $images) { $writer.Write([byte[]]$image.data) }
    } finally { $writer.Dispose() }

    $metadata = "$env:WINDIR\System32\WinMetadata"
    $common = @('/nologo','/platform:x64','/codepage:65001','/optimize+','/warnaserror+',
        "/r:$metadata\Windows.UI.winmd","/r:$metadata\Windows.Foundation.winmd","/r:$metadata\Windows.Data.winmd",
        "/r:$framework\System.Runtime.dll","/r:$framework\System.Runtime.InteropServices.WindowsRuntime.dll",
        "/r:$framework\System.Runtime.WindowsRuntime.dll",'src\Notifications.cs',
        '/resource:src\Main.xaml,Main.xaml','/resource:src\Strings.txt,Strings.txt',
        '/resource:build\notification.png,notification.png',
        '/win32manifest:src\app.manifest','/win32icon:build\app.ico','/r:System.Runtime.Serialization.dll',
        "/r:$framework\WPF\WindowsBase.dll","/r:$framework\WPF\PresentationCore.dll",
        "/r:$framework\WPF\PresentationFramework.dll","/r:$framework\System.Xaml.dll",
        'src\App.cs','src\TrayIcon.cs','src\InputCue.cs','src\Memory.cs','src\Smart.cs','src\Preferences.cs','src\UiText.cs')
    & $compiler /target:winexe /out:build\RAMOptimizer.exe @common
    if ($LASTEXITCODE) { throw 'Build failed' }
    if ($Test) {
        & $compiler /target:exe /define:CHECKS /out:build\Checks.exe /main:RamOptimizer.Checks /r:System.Windows.Forms.dll /r:System.Drawing.dll @common 'tests\Checks.cs'
        if ($LASTEXITCODE) { throw 'Test build failed' }
        & .\build\Checks.exe
        if ($LASTEXITCODE) { throw 'Checks failed' }
    }
    if ($NoPublish) {
        Get-Item -LiteralPath .\build\RAMOptimizer.exe | Select-Object FullName,Length
    } else {
        New-Item -ItemType Directory -Path dist -Force | Out-Null
        Copy-Item -LiteralPath .\build\RAMOptimizer.exe -Destination .\dist\RAMOptimizer.exe
        $digest = (Get-FileHash -Algorithm SHA256 -LiteralPath .\dist\RAMOptimizer.exe).Hash.ToLowerInvariant()
        Set-Content -LiteralPath .\dist\SHA256SUMS.txt -Value "$digest  RAMOptimizer.exe" -Encoding ASCII
        Get-Item -LiteralPath .\dist\RAMOptimizer.exe | Select-Object FullName,Length
    }
} finally { Pop-Location }
