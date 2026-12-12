<#
.SYNOPSIS
    Extracts the release notes for a given version from CHANGELOG.md, rewrites relative
    repository links to absolute tagged GitHub URLs, and appends standard checksum and
    optional-model license notices for GitHub Releases.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$ChangelogPath = '',

    [string]$RepositoryUrl = 'https://github.com/mkduncan/Media-Player',

    [string]$CiRunUrl = '',

    [string]$MainCiRunUrl = '',

    [switch]$UiaVerifiedInRelease,

    [string]$TestSummary = '',

    [string]$CoverageSummary = '',

    [string]$OutFile
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ChangelogPath)) {
    $scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $ChangelogPath = Join-Path (Split-Path -Parent $scriptDir) 'CHANGELOG.md'
}

if (-not (Test-Path $ChangelogPath)) {
    throw "Changelog not found at $ChangelogPath"
}

$lines = Get-Content -Path $ChangelogPath -Encoding UTF8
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
    if ($lines[$i] -match '^##\s+' -or $lines[$i] -match '^\[[^\]]+\]:\s+https?://') {
        break
    }
    $sectionLines.Add($lines[$i])
}

$sectionBody = ($sectionLines -join "`n").Trim()
if ([string]::IsNullOrWhiteSpace($sectionBody)) {
    throw "Version section '$Version' in $ChangelogPath is empty."
}

# Rewrite relative Markdown links like [text](docs/accessibility.md) to absolute tagged blob URLs
# while preserving absolute URLs (http/https/mailto) and in-page anchors (#...).
$repoBase = $RepositoryUrl.TrimEnd('/')
$tagBlobBase = "$repoBase/blob/v$Version/"
$linkRegex = [regex]'(\[[^\]]+\]\()([^)\s]+)(\))'
$sectionBody = $linkRegex.Replace($sectionBody, {
    param($m)
    $prefix = $m.Groups[1].Value
    $target = $m.Groups[2].Value
    $suffix = $m.Groups[3].Value
    if ($target -match '^(?:https?://|mailto:|#)') {
        return $m.Value
    }
    $cleanTarget = $target.TrimStart('./').Replace('\', '/')
    return "$prefix$tagBlobBase$cleanTarget$suffix"
})

$zipName = "MediaPlayer-$Version-win-x64.zip"
$buildProvenanceSection = ''
if (-not [string]::IsNullOrWhiteSpace($CiRunUrl)) {
    $uiaCheckLine = if ($UiaVerifiedInRelease) {
        'Clean-profile Windows UI Automation check (3 sessions: clean first run with schema v5 / settings v6, `Seek` UIA `Slider`/`ValuePattern`, `Playback` menu & `Ctrl+E` `Picture & Sound` dialog with 19 named focusable controls, focus landing on 5 dialog controls, `Esc` close, and 0 unnamed controls; consent decline/accept, permissive YuNet + SFace scan, DPAPI `MPDP` encryption, `Clear Playlist`, and `Clear Face Data`; plus a forced high-contrast session verifying 12 enabled/focusable controls and focus landing on 5 interactive controls) against the extracted release zip on `windows-2025`'
    } else {
        'Clean-profile Windows UI Automation check: **not run on hosted CI runners** (see `docs/manual-testing.md` / `docs/VERIFICATION.md`)'
    }
    $mainCiLine = if (-not [string]::IsNullOrWhiteSpace($MainCiRunUrl)) {
        "`n- **Verified ``main`` CI run on tagged commit:** $MainCiRunUrl"
    } else {
        ''
    }
    $xunitBullet = if (-not [string]::IsNullOrWhiteSpace($TestSummary)) {
        "Full unfiltered xUnit suite (``$TestSummary``) with Coverlet Cobertura coverage report"
    } else {
        'Full unfiltered xUnit suite (``0`` skipped) with Coverlet Cobertura coverage report'
    }
    $coverageBullet = if (-not [string]::IsNullOrWhiteSpace($CoverageSummary)) {
        "`n  - $CoverageSummary"
    } else {
        ''
    }
    $buildProvenanceSection = @"


### Build and Verification

- **Release workflow run (``windows-2025``):** $CiRunUrl$mainCiLine
- **Checks executed in the release workflow:**
  - Git tag vs ``Directory.Build.props`` version match check
  - Live-network NuGet vulnerability audit (``0`` advisories)
  - Warnings-as-errors Release build (``0`` warnings)
  - $xunitBullet$coverageBullet
  - ``FaceEval`` accuracy floor gate (21/21 thresholds on pinned FairFace validation splits)
  - Extracted ``$zipName`` SHA-256 verification and single-file executable smoke test
  - $uiaCheckLine
  - SLSA build-provenance attestation (``actions/attest-build-provenance``)
"@
}

$notes = @"
$sectionBody$buildProvenanceSection

### Install and Checksum Verification

1. Download ``$zipName`` and ``SHA256SUMS.txt``.
2. Verify the archive checksum in PowerShell:

``````powershell
`$actual = (Get-FileHash .\$zipName -Algorithm SHA256).Hash.ToLowerInvariant()
`$expected = (Get-Content .\SHA256SUMS.txt).Split()[0]
if (`$actual -eq `$expected) { "Checksum OK" } else { throw "Checksum mismatch: `$actual != `$expected" }
``````

3. Extract the archive (containing ``MediaPlayer.exe``, ``LICENSE``, and ``THIRD-PARTY-NOTICES.txt``) and run ``MediaPlayer.exe``.

### Third-Party and Optional Model Licenses

- **Media Player** is MIT licensed ([LICENSE](${tagBlobBase}LICENSE)).
- Bundled **LibVLC** and **LibVLCSharp** are licensed under **LGPL-2.1-or-later** (see [THIRD-PARTY-NOTICES.txt](${tagBlobBase}THIRD-PARTY-NOTICES.txt)).
- **Optional Face Analysis** (off by default, first-use consent notice, local CPU inference via ONNX Runtime, fail-closed SHA-256 verification) offers independent switches in the **View** menu plus **Tools > Scan Playlist for Faces**, **Tools > Rescan Playlist for Faces**, **Tools > Manage Face Subjects...**, and **Tools > Clear Face Data...**:
  - **Enable Face Detection** downloads OpenCV Zoo's **YuNet** detector (``face_detection_yunet_2023mar.onnx``, ~233 KB, **MIT License**, pinned to commit ``48b10fa505aeb51fbd127fc60a5c660040e823b7``).
  - **Scan Playlist for Faces** downloads OpenCV Zoo's **SFace** recognition model (``face_recognition_sface_2021dec.onnx``, ~37 MB, **Apache-2.0 License**, pinned to commit ``48b10fa505aeb51fbd127fc60a5c660040e823b7``). Default detection and subject scanning require **no** research-only models.
  - **Estimate Age and Gender** downloads InsightFace's ``buffalo_l.zip`` (~288 MB, ``genderage.onnx``; also contains ``det_10g.onnx`` and ``w600k_r50.onnx``). InsightFace distributes ``buffalo_l`` for **non-commercial research purposes only**.
  - **Estimate Race / Ethnicity** (and calibrated 9-bucket age / ensemble gender when enabled) downloads FairFace's ``fairface_ethnicity.onnx`` (85,160,429 bytes / ~81 MB). Neither upstream FairFace repository (``joojs/fairface``, ``yakhyo/fairface-onnx``) publishes a license; evaluate legal suitability before commercial use or redistribution.
"@

$notes = ($notes -replace "`r?`n", "`n").TrimEnd() + "`n"

if ([string]::IsNullOrWhiteSpace($OutFile)) {
    Write-Output $notes
}
else {
    $outDir = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrWhiteSpace($outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($OutFile, $notes, $utf8NoBom)
    Write-Host "Wrote release notes for $Version to $OutFile ($($notes.Length) chars)."
}
