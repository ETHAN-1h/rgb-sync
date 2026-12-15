# Builds RgbSync.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
#   .\build.ps1
#   .\build.ps1 -Out somewhere\RgbSync.exe
param([string]$Out = 'RgbSync.exe')
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
Set-Location $PSScriptRoot
& $csc /nologo /target:winexe /optimize+ /codepage:65001 "/out:$Out" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll RgbSync.cs
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $(Resolve-Path $Out)"
