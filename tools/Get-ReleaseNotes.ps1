<#
.SYNOPSIS
    Extracts the release notes for a given version from CHANGELOG.md and appends
    standard checksum and optional-model license notices for GitHub Releases.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$ChangelogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'CHANGELOG.md'),

    [string]$OutFile
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ChangelogPath)) {
    throw "Changelog not found at $ChangelogPath"
}

$lines = Get-Content -Path $ChangelogPath
$escapedVersion = [regex]::Escape($Version)
$headingPattern = "^##\s+\[?$escapedVersion\]?(?:\s|$)"

$startIndex = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match $headingPattern) {
        $startIndex = $i + 1
        break
    }
}

if ($startIndex -lt 0) {
    throw "Version section '$Version' not found in $ChangelogPath."
}

$sectionLines = New-Object System.Collections.Generic.List[string]
for ($i = $startIndex; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^##\s+') {
        break
    }
    $sectionLines.Add($lines[$i])
}

$sectionBody = ($sectionLines -join "`n").Trim()
if ([string]::IsNullOrWhiteSpace($sectionBody)) {
    throw "Version section '$Version' in $ChangelogPath is empty."
}

$zipName = "MediaPlayer-$Version-win-x64.zip"
$notes = @"
$sectionBody

### Install and Checksum Verification

1. Download ``$zipName`` and ``SHA256SUMS.txt``.
2. Verify the archive checksum in PowerShell:

``````powershell
(Get-FileHash .\$zipName -Algorithm SHA256).Hash.ToLowerInvariant()
Get-Content .\SHA256SUMS.txt
``````

3. Extract the archive (contains ``MediaPlayer.exe``, ``LICENSE``, and ``THIRD-PARTY-NOTICES.txt``) and run ``MediaPlayer.exe``.

### Third-Party and Optional Model Licenses

- **Media Player** is MIT licensed (``LICENSE``).
- Bundled **LibVLC** and **LibVLCSharp** are licensed under **LGPL-2.1-or-later** (see ``THIRD-PARTY-NOTICES.txt``).
- **Optional Face Analysis** (off by default, local CPU inference via ONNX Runtime) offers independent switches in the **View** menu plus **Tools > Scan Playlist for Faces**:
  - **Enable Face Detection** (``det_10g.onnx``), **Scan Playlist for Faces** (``w600k_r50.onnx``), and **Estimate Age and Gender** (``genderage.onnx``) download InsightFace's ``buffalo_l.zip`` (~288 MB, extracted once; SHA-256 verified). InsightFace distributes ``buffalo_l`` for **non-commercial research purposes only**.
  - **Estimate Race / Ethnicity** downloads FairFace's ``fairface_ethnicity.onnx`` (85,160,429 bytes / ~81 MB; SHA-256 verified). Neither upstream FairFace repository (``joojs/fairface``, ``yakhyo/fairface-onnx``) publishes a license; evaluate legal suitability before commercial use or redistribution.
"@

$notes = ($notes -replace "`r?`n", "`n").TrimEnd() + "`n"

if ([string]::IsNullOrWhiteSpace($OutFile)) {
    Write-Output $notes
}
else {
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($OutFile, $notes, $utf8NoBom)
    Write-Host "Wrote release notes for $Version to $OutFile ($($notes.Length) chars)."
}
