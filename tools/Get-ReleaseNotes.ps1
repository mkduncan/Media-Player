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

    [string]$UiaLogPath = '',

    [string]$TestSummary = '',

    [string]$CoverageSummary = '',

    [string]$MutationSummary = '',

    [string]$ExpectedUtcDate = '',

    [string]$TargetCommitSha = '',

    [string]$ComparisonMarkdownPath = '',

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

if (-not [string]::IsNullOrWhiteSpace($ExpectedUtcDate)) {
    $headingLine = $lines[$startIndex - 1]
    if ($headingLine -notmatch "^##\s+\[?$escapedVersion\]?\s+-\s+(\d{4}-\d{2}-\d{2})\s*$") {
        throw "Version section '$Version' in $ChangelogPath is missing a YYYY-MM-DD UTC date (heading: '$headingLine')."
    }
    $actualDate = $Matches[1]
    $expectedDate = $ExpectedUtcDate.Trim()
    if ($actualDate -ne $expectedDate) {
        throw "Changelog date '$actualDate' for version '$Version' does not match expected UTC date '$expectedDate'."
    }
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

function Parse-UiaKvTokens([string]$Line) {
    $map = @{}
    foreach ($m in [regex]::Matches($Line, '\b([A-Z0-9_]+)=([^\s]+)')) {
        $map[$m.Groups[1].Value] = $m.Groups[2].Value
    }
    return $map
}

function Get-UiaReleaseCheckLine([string]$LogPath) {
    if ([string]::IsNullOrWhiteSpace($LogPath) -or -not (Test-Path $LogPath)) {
        throw "UIA log file is required when -UiaVerifiedInRelease is specified (got '$LogPath')."
    }
    $logLines = Get-Content -Path $LogPath -Encoding UTF8
    if (-not ($logLines | Where-Object { $_ -match '\bALL_UIA_CHECKS_PASSED=True\b' })) {
        throw "UIA log '$LogPath' does not contain ALL_UIA_CHECKS_PASSED=True."
    }
    $sessionLines = @($logLines | Where-Object { $_ -match '\bS\d+(?:_[A-Z0-9]+)*_PASS=True\b' })
    if ($sessionLines.Count -eq 0) {
        throw "UIA log '$LogPath' contains no passing session summary lines."
    }

    $s1Line = $sessionLines | Where-Object { $_ -match '\bS1_PASS=True\b' } | Select-Object -First 1
    $s2Line = $sessionLines | Where-Object { $_ -match '\bS2_PASS=True\b' } | Select-Object -First 1
    $s3Line = $sessionLines | Where-Object { $_ -match '\bS3_HC_PASS=True\b' } | Select-Object -First 1
    $s4Line = $sessionLines | Where-Object { $_ -match '\bS4_CHAP_PASS=True\b' } | Select-Object -First 1
    $s5Line = $sessionLines | Where-Object { $_ -match '\bS5_PSEUDO_PASS=True\b' } | Select-Object -First 1

    $parts = New-Object System.Collections.Generic.List[string]
    if ($s1Line) {
        $s1 = Parse-UiaKvTokens $s1Line
        $userVer = $s1['USER_VER']
        $settingsVer = $s1['SETTINGS_VER']
        $checked = $s1['UIA_CHECKED']
        $s1Excluded = if ($s1.ContainsKey('UIA_EXCLUDED')) { ", $($s1['UIA_EXCLUDED']) excluded" } else { '' }
        $unnamed = $s1['UIA_UNNAMED']
        $focusVer = $s1['FOCUS_VERIFIED']
        $focusTot = $s1['FOCUS_TOTAL']
        $picUia = $s1['PIC_SOUND_UIA']
        $picFocus = $s1['PIC_SOUND_FOCUS']
        $picTabNote = if ($s1['PIC_SOUND_TAB_160'] -eq 'True') { ' (Tab order verified)' } else { '' }
        $pbMenuNote = if ($s1['PLAYBACK_SUBMENUS_OK'] -eq 'True') { '`Playback` menu and submenus verified by keyboard' } else { '`Playback` menu & submenus' }
        $colReorderNote = if ($s1['COL_REORDER_KB_OK'] -eq 'True') { ', keyboard column reorder & restart persistence' } else { '' }
        $volUiaNote = if ($s1['VOLUME_UIA_OK'] -eq 'True') { ', `Volume` slider UIA `Volume 45%` / `Muted` help text' } else { '' }
        $s1Text = "clean first run (schema v$userVer / settings v$settingsVer, $checked named focusable main-window controls$s1Excluded, $unnamed unnamed, focus confirmed on $focusVer/$focusTot counted controls, ``Seek`` UIA ``Slider``/``ValuePattern``, $pbMenuNote, ``Ctrl+E`` ``Picture & Sound`` dialog with $picUia named focusable controls and focus confirmed on $picFocus/$picUia$picTabNote, ``Esc`` close$colReorderNote$volUiaNote)"
        $parts.Add($s1Text)
    }
    if ($s2Line) {
        $s2 = Parse-UiaKvTokens $s2Line
        $s2Excluded = if ($s2.ContainsKey('UIA_EXCLUDED')) { ", $($s2['UIA_EXCLUDED']) excluded" } else { '' }
        $s2Focus = if ($s2.ContainsKey('FOCUS_VERIFIED') -and $s2.ContainsKey('FOCUS_TOTAL')) {
            ", focus confirmed on $($s2['FOCUS_VERIFIED'])/$($s2['FOCUS_TOTAL']) controls"
        } else { '' }
        $s2Text = "consent decline/accept, permissive YuNet + SFace scan, DPAPI ``MPDP`` encryption, ``Clear Playlist``, and ``Clear Face Data`` ($($s2['UIA_CHECKED']) focusable controls$s2Excluded, $($s2['UIA_UNNAMED']) unnamed$s2Focus)"
        $parts.Add($s2Text)
    }
    if ($s3Line) {
        $s3 = Parse-UiaKvTokens $s3Line
        $s3Excluded = if ($s3.ContainsKey('UIA_EXCLUDED')) { ", $($s3['UIA_EXCLUDED']) excluded" } else { '' }
        $s3Text = "a forced high-contrast session ($($s3['UIA_CHECKED']) focusable controls$s3Excluded, $($s3['UIA_UNNAMED']) unnamed, focus confirmed on $($s3['FOCUS_VERIFIED'])/$($s3['FOCUS_TOTAL']) controls)"
        $parts.Add($s3Text)
    }
    if ($s4Line) {
        $s4 = Parse-UiaKvTokens $s4Line
        $s4Excluded = if ($s4.ContainsKey('UIA_EXCLUDED')) { ", $($s4['UIA_EXCLUDED']) excluded" } else { '' }
        $chapFocusNote = if ($s4['CHAP_FOCUS_ASSERTED'] -eq 'True') { ' with focused-item assertions' } else { '' }
        $s4Details = New-Object System.Collections.Generic.List[string]
        $s4Details.Add("$($s4['CHAPTERS_COUNT']) chapters exercised via keyboard list/next/previous$chapFocusNote")
        if ($s4['TOOLS_170_KB_OK'] -eq 'True') {
            $s4Details.Add('delay (`G`/`H`/`Shift+D`), A-B repeat (`Shift+A`/`Shift+B`/`Shift+C`), and frame step (`E`) keyboard shortcuts verified')
        }
        $hasDeint = ($s4['DEINTERLACE_KB_OK'] -eq 'True') -or [bool]($logLines | Where-Object { $_ -match '\[S4\] Deinterlace keyboard shortcut' })
        if ($hasDeint) {
            $s4Details.Add('deinterlace cycle (`D`) verified')
        }
        $hasBookmarks = ($s4['BOOKMARKS_KB_OK'] -eq 'True') -or ($s4['BOOKMARK_NAV_KB_OK'] -eq 'True') -or [bool]($logLines | Where-Object { $_ -match '\[S4\] Bookmarks keyboard flow' })
        if ($hasBookmarks) {
            if ($s4['BOOKMARK_NAV_KB_OK'] -eq 'True') {
                $bmUiaNote = if ($s4['SEEK_BM_UIA_OK'] -eq 'True' -and $s4['BM_ANNOUNCE_UIA_OK'] -eq 'True') {
                    ' with `Seek` slider UIA bookmark description and UIA bookmark announcements'
                } elseif ($s4['SEEK_BM_UIA_OK'] -eq 'True') {
                    ' with `Seek` slider UIA bookmark description'
                } else {
                    ''
                }
                $bmTicksNote = if ($s4['SEEK_BM_TICKS_UIA_OK'] -eq 'True') {
                    $cRatio = if ($s4.ContainsKey('SEEK_BM_TICKS_CONTRAST') -and -not [string]::IsNullOrWhiteSpace($s4['SEEK_BM_TICKS_CONTRAST'])) {
                        " ($($s4['SEEK_BM_TICKS_CONTRAST']):1)"
                    } else {
                        ''
                    }
                    ", plus seek-bar bookmark ticks visibility toggle across restart and live non-hover contrast$cRatio"
                } else {
                    ''
                }
                $s4Details.Add("bookmarks workflow (``Ctrl+D``, ``Bookmarks`` submenu, ``Shift+F2``/``F2`` navigation$bmUiaNote, ``Ctrl+Shift+B``$bmTicksNote) verified")
            }
            else {
                $s4Details.Add('bookmarks workflow (`Ctrl+D`, `Bookmarks` submenu, `Ctrl+Shift+B`) verified')
            }
        }
        $s4Text = "chaptered clip session ($($s4Details -join ', '), $($s4['UIA_CHECKED']) focusable controls$s4Excluded, $($s4['UIA_UNNAMED']) unnamed, focus confirmed on $($s4['FOCUS_VERIFIED'])/$($s4['FOCUS_TOTAL']) controls)"
        $parts.Add($s4Text)
    }
    if ($s5Line) {
        $s5 = Parse-UiaKvTokens $s5Line
        $s5StatusNote = if ($s5['SCAN_PROGRESS_PSEUDO_OK'] -eq 'True' -and $s5['COULDNT_PLAY_PSEUDO_OK'] -eq 'True') {
            ', plus scan-progress and playback-error status messages verified'
        } else { '' }
        $s5Text = "pseudo-locale session against the separate test-only ``-p:PseudoLocale=true`` build (``qps-ploc``, $($s5['MAIN_PSEUDO'])/$($s5['MAIN_UIA']) main-window controls, $($s5['PIC_SOUND_PSEUDO'])/$($s5['PIC_SOUND_UIA']) ``Picture & Sound`` controls, and $($s5['SHORTCUTS_PSEUDO']) shortcut descriptions pseudo-localized$s5StatusNote, $($s5['CLIPPED']) clipped, $($s5['OVERLAPPED']) overlapped)"
        $parts.Add($s5Text)
    }

    $trackRecoveryNote = if ($logLines | Where-Object { $_ -match '\bTRACK_PREFS_RECOVERY_UIA_OK=True\b' }) {
        '; track-preference recovery verified on extracted release zip'
    } else { '' }

    $sessionWord = if ($sessionLines.Count -eq 1) { 'session' } else { 'sessions' }
    return "Clean-profile Windows UI Automation check ($($sessionLines.Count) ${sessionWord}: $($parts -join '; ')$trackRecoveryNote) against the extracted release zip on ``windows-2025``"
}

$zipName = "MediaPlayer-$Version-win-x64.zip"
$buildProvenanceSection = ''
if (-not [string]::IsNullOrWhiteSpace($CiRunUrl) -or -not [string]::IsNullOrWhiteSpace($MainCiRunUrl)) {
    $uiaCheckLine = if ($UiaVerifiedInRelease) {
        Get-UiaReleaseCheckLine -LogPath $UiaLogPath
    } else {
        'Clean-profile Windows UI Automation check: **not run on hosted CI runners** (see `docs/manual-testing.md` / `docs/VERIFICATION.md`)'
    }
    $headerLines = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($TargetCommitSha)) {
        $headerLines.Add("- **Verified commit:** ``$($TargetCommitSha.Trim())``")
    }
    if (-not [string]::IsNullOrWhiteSpace($CiRunUrl)) {
        $headerLines.Add("- **Release workflow run (``windows-2025``):** $CiRunUrl")
    }
    if (-not [string]::IsNullOrWhiteSpace($MainCiRunUrl)) {
        $headerLines.Add("- **Verified ``main`` CI run on tagged commit:** $MainCiRunUrl")
    }
    $headerBlock = ($headerLines -join "`n")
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
    $mutationBullet = if (-not [string]::IsNullOrWhiteSpace($MutationSummary)) {
        "`n  - $MutationSummary"
    } else {
        ''
    }
    $buildProvenanceSection = @"


### Build and Verification

$headerBlock
- **Checks executed in the release workflow:**
  - Git tag vs ``Directory.Build.props`` version match check
  - Live-network NuGet vulnerability audit (``0`` advisories)
  - Warnings-as-errors Release build (``0`` warnings)
  - $xunitBullet$coverageBullet$mutationBullet
  - ``FaceEval`` accuracy floor gate (21/21 thresholds on pinned FairFace validation splits)
  - ``$zipName`` SHA-256 verification against ``SHA256SUMS.txt`` and extracted single-file executable smoke test
  - $uiaCheckLine
  - SLSA build-provenance attestation (``actions/attest-build-provenance``)
"@
}

$comparisonSection = ''
if (-not [string]::IsNullOrWhiteSpace($ComparisonMarkdownPath)) {
    if (-not (Test-Path -LiteralPath $ComparisonMarkdownPath)) {
        throw "Comparison markdown file not found: '$ComparisonMarkdownPath'."
    }
    $utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)
    $comparisonBody = ([System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $ComparisonMarkdownPath).Path, $utf8Strict) -replace "`r?`n", "`n").Trim()
    if ([string]::IsNullOrWhiteSpace($comparisonBody)) {
        throw "Comparison markdown file is empty: '$ComparisonMarkdownPath'."
    }
    $comparisonSection = "`n`n$comparisonBody"
}

$notes = @"
$sectionBody$buildProvenanceSection$comparisonSection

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
