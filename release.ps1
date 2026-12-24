# Publishes a new version: sets the version number, builds, commits, tags, pushes
# and creates a GitHub release with the exe attached as RgbSync-<version>-Windows.exe.
#   .\release.ps1 -Version 1.1.0
param([Parameter(Mandatory = $true)][string]$Version)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Invoke-Git { git @args; if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed" } }

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Use a version like 1.2.0" }
$here = Join-Path $PSScriptRoot 'RgbSync.exe'
if (Get-Process RgbSync -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $here }) {
    throw "Close the RGB Sync running from this folder first (tray icon > Exit) so the exe can be rebuilt"
}
if (git tag -l "v$Version") { throw "v$Version has already been released" }

$dirty = git status --porcelain | Where-Object { $_ -notmatch 'CHANGELOG\.md$' }
if ($dirty) { throw "Commit your changes first (only CHANGELOG.md may have uncommitted edits):`n$($dirty -join "`n")" }

# Release notes = this version's section of the changelog
$log = Get-Content CHANGELOG.md -Encoding UTF8
$start = [array]::FindIndex([string[]]$log, [Predicate[string]] { param($l) $l -match "^## \[$([regex]::Escape($Version))\]" })
if ($start -lt 0) { throw "Add a '## [$Version] - date' section to CHANGELOG.md first" }
$end = $start + 1
while ($end -lt $log.Count -and $log[$end] -notmatch '^## \[') { $end++ }
$notes = ($log[($start + 1)..($end - 1)] -join "`n").Trim()

# Stamp the version into the source
$src = [IO.File]::ReadAllText("$PSScriptRoot\RgbSync.cs")
$src = $src -replace 'AssemblyVersion\("[\d.]+"\)', "AssemblyVersion(`"$Version.0`")"
$src = $src -replace 'AssemblyFileVersion\("[\d.]+"\)', "AssemblyFileVersion(`"$Version.0`")"
$src = $src -replace 'AssemblyInformationalVersion\("[\d.]+"\)', "AssemblyInformationalVersion(`"$Version`")"
$src = $src -replace 'public const string Version = "[\d.]+";', "public const string Version = `"$Version`";"
[IO.File]::WriteAllText("$PSScriptRoot\RgbSync.cs", $src, (New-Object Text.UTF8Encoding $false))

.\build.ps1

# Don't publish anything Windows Defender objects to (it would block people's downloads).
$mp = Join-Path $env:ProgramFiles 'Windows Defender\MpCmdRun.exe'
if (Test-Path $mp) {
    $scan = & $mp -Scan -ScanType 3 -File (Join-Path $PSScriptRoot 'RgbSync.exe') -DisableRemediation
    if ($LASTEXITCODE -ne 0) {
        git checkout -- RgbSync.cs
        throw "Windows Defender flagged the new RgbSync.exe - not releasing.`n$($scan -join "`n")"
    }
    Write-Host "Windows Defender scan: clean"
}

Invoke-Git add RgbSync.cs CHANGELOG.md
git diff --cached --quiet
if ($LASTEXITCODE -ne 0) { Invoke-Git commit -m "Release v$Version" }
Invoke-Git tag -a "v$Version" -m "RGB Sync v$Version"
Invoke-Git push origin HEAD
Invoke-Git push origin "v$Version"

$notesFile = Join-Path $env:TEMP "rgbsync-notes-$Version.md"
[IO.File]::WriteAllText($notesFile, $notes, (New-Object Text.UTF8Encoding $false))
# Upload with the version in the file name, so the Releases page shows which version each download is
$asset = Join-Path $env:TEMP "RgbSync-$Version-Windows.exe"
Copy-Item (Join-Path $PSScriptRoot 'RgbSync.exe') $asset -Force
gh release create "v$Version" $asset --title "RGB Sync v$Version" --notes-file $notesFile
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
Remove-Item $notesFile, $asset
Write-Host "Released v$Version"
