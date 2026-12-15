# Builds RgbSync.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# If OpenRGB is installed, a copy of it is built into the exe so it runs on PCs without OpenRGB.
#   .\build.ps1                         (uses C:\Program Files\OpenRGB)
#   .\build.ps1 -OpenRgbDir D:\OpenRGB  (bundle a different OpenRGB folder)
param(
    [string]$OpenRgbDir = (Join-Path $env:ProgramFiles 'OpenRGB'),
    [string]$Out = 'RgbSync.exe'
)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
Set-Location $PSScriptRoot

$refs = '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
        '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll'
$extra = @()

if (Test-Path (Join-Path $OpenRgbDir 'OpenRGB.exe')) {
    $obj = Join-Path $PSScriptRoot 'obj'
    $stage = Join-Path $obj 'openrgb'
    $zip = Join-Path $obj 'OpenRGB.zip'
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    if (Test-Path $zip) { Remove-Item $zip -Force }
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item (Join-Path $OpenRgbDir '*') $stage -Recurse
    Copy-Item (Join-Path $PSScriptRoot 'licenses\OpenRGB-GPL-2.0.txt') (Join-Path $stage 'LICENSE-GPL-2.0.txt')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $extra += "/resource:$zip,OpenRGB.zip"
    Write-Host "Bundling OpenRGB from $OpenRgbDir"
}
else {
    Write-Warning "OpenRGB not found at $OpenRgbDir - building without OpenRGB built in"
}

& $csc /nologo /target:winexe /optimize+ /codepage:65001 "/out:$Out" @refs @extra RgbSync.cs
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $(Resolve-Path $Out) ($([math]::Round((Get-Item $Out).Length / 1MB, 1)) MB)"
