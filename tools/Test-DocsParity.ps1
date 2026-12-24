<#
.SYNOPSIS
    Fast cross-platform checks for documentation encoding/mojibake, schema-version and shortcut-count
    parity across README.md, docs/architecture.md, AGENTS.md, and code, plus workflow timeout caps.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $RepoRoot = Split-Path -Parent $scriptDir
}
$RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path

$textCheckScript = Join-Path $RepoRoot 'tools' 'Test-ReleaseNotesText.ps1'
if (-not (Test-Path -LiteralPath $textCheckScript -PathType Leaf)) {
    throw "Missing validator script: $textCheckScript"
}

$utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
$failures = New-Object System.Collections.Generic.List[string]

# 1. Encoding, control-character, and mojibake checks on top-level and docs markdown files.
$docFiles = New-Object System.Collections.Generic.List[System.IO.FileInfo]
foreach ($top in @('README.md', 'CHANGELOG.md', 'AGENTS.md')) {
    $p = Join-Path $RepoRoot $top
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
        $failures.Add("Missing required doc file: $top")
    }
    else {
        $docFiles.Add((Get-Item -LiteralPath $p))
    }
}
$docsDir = Join-Path $RepoRoot 'docs'
if (Test-Path -LiteralPath $docsDir -PathType Container) {
    foreach ($f in (Get-ChildItem -LiteralPath $docsDir -Filter '*.md' -File | Sort-Object Name)) {
        $docFiles.Add($f)
    }
}
foreach ($df in $docFiles) {
    if ($df.Name -ieq 'VERIFICATION.md') {
        # VERIFICATION.md quotes historical literal "^@" artifacts in its ledger; still enforce
        # strict UTF-8, no control characters, no U+FFFD, and no mojibake sequences.
        $vText = [System.IO.File]::ReadAllText($df.FullName, $utf8Strict)
        for ($i = 0; $i -lt $vText.Length; $i++) {
            $code = [int][char]$vText[$i]
            if ($code -eq 0x0A -or $code -eq 0x0D) { continue }
            if (($code -lt 0x20) -or ($code -ge 0x7F -and $code -le 0x9F) -or $code -eq 0xFFFD) {
                $failures.Add("VERIFICATION.md: disallowed character U+$($code.ToString('X4')) at offset $i.")
                break
            }
        }
        $moji = @(
            "$([char]0x00E2)$([char]0x20AC)$([char]0x2014)",
            "$([char]0x00E2)$([char]0x20AC)$([char]0x2013)",
            "$([char]0x00E2)$([char]0x20AC)$([char]0x2019)",
            "$([char]0x00C2)$([char]0x00B7)",
            "$([char]0x00C3)$([char]0x0097)"
        )
        foreach ($seq in $moji) {
            if ($vText.IndexOf($seq, [System.StringComparison]::Ordinal) -ge 0) {
                $failures.Add("VERIFICATION.md: suspected mojibake sequence detected.")
                break
            }
        }
        continue
    }
    try {
        & $textCheckScript -Path $df.FullName | Out-Null
    }
    catch {
        $failures.Add("Doc text validation failed for $($df.Name): $($_.Exception.Message)")
    }
}

# 2. Schema version parity: PlaylistDatabase.cs vs README.md, docs/architecture.md, AGENTS.md.
$dbPath = Join-Path $RepoRoot 'src' 'MediaPlayer' 'Playlist' 'PlaylistDatabase.cs'
$dbText = [System.IO.File]::ReadAllText($dbPath, $utf8Strict)
$schemaMatch = [regex]::Match($dbText, 'CurrentSchemaVersion\s*=\s*(\d+)')
if (-not $schemaMatch.Success) {
    throw "Could not read CurrentSchemaVersion from $dbPath"
}
$expectedSchema = $schemaMatch.Groups[1].Value

$readmeText = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'README.md'), $utf8Strict)
$readmeSchemas = [regex]::Matches($readmeText, '(?:`playlist\.db`|SQLite)\s*\(`user_version\s*=\s*(\d+)`\)')
if ($readmeSchemas.Count -lt 2) {
    $failures.Add("README.md: expected >= 2 schema-version declarations, found $($readmeSchemas.Count).")
}
foreach ($m in $readmeSchemas) {
    if ($m.Groups[1].Value -ne $expectedSchema) {
        $failures.Add("README.md: schema version '$($m.Groups[1].Value)' != code '$expectedSchema'.")
    }
}

$archText = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'docs' 'architecture.md'), $utf8Strict)
$archSchemas = [regex]::Matches($archText, '`(?:PRAGMA\s+)?user_version\s*=\s*(\d+)`')
if ($archSchemas.Count -lt 2) {
    $failures.Add("docs/architecture.md: expected >= 2 schema-version declarations, found $($archSchemas.Count).")
}
foreach ($m in $archSchemas) {
    if ($m.Groups[1].Value -ne $expectedSchema) {
        $failures.Add("docs/architecture.md: schema version '$($m.Groups[1].Value)' != code '$expectedSchema'.")
    }
}

$agentsText = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'AGENTS.md'), $utf8Strict)
$agentsSchemas = [regex]::Matches($agentsText, '`PRAGMA user_version`\s*\(currently\s*`(\d+)`')
if ($agentsSchemas.Count -ne 1) {
    $failures.Add("AGENTS.md: expected 1 schema-version declaration, found $($agentsSchemas.Count).")
}
elseif ($agentsSchemas[0].Groups[1].Value -ne $expectedSchema) {
    $failures.Add("AGENTS.md: schema version '$($agentsSchemas[0].Groups[1].Value)' != code '$expectedSchema'.")
}

# 3. Shortcut count parity: MainForm.Help.cs vs README.md caption and table.
$helpPath = Join-Path $RepoRoot 'src' 'MediaPlayer' 'UI' 'MainForm.Help.cs'
$helpText = [System.IO.File]::ReadAllText($helpPath, $utf8Strict)
$scStart = $helpText.IndexOf('KeyboardShortcuts', [System.StringComparison]::Ordinal)
if ($scStart -lt 0) {
    throw "Could not locate KeyboardShortcuts in $helpPath"
}
$scEnd = $helpText.IndexOf('};', $scStart, [System.StringComparison]::Ordinal)
if ($scEnd -le $scStart) {
    throw "Could not locate end of KeyboardShortcuts in $helpPath"
}
$scBlock = $helpText.Substring($scStart, $scEnd - $scStart)
$expectedShortcuts = [regex]::Matches($scBlock, '\bnew\s*\(\s*grp').Count
if ($expectedShortcuts -lt 1) {
    throw "Could not count KeyboardShortcuts entries in $helpPath"
}

$captionMatches = [regex]::Matches($readmeText, 'list all (\d+)')
if ($captionMatches.Count -ne 1) {
    $failures.Add("README.md: expected 1 'list all N' caption, found $($captionMatches.Count).")
}
elseif ([int]$captionMatches[0].Groups[1].Value -ne $expectedShortcuts) {
    $failures.Add("README.md: caption count '$($captionMatches[0].Groups[1].Value)' != code '$expectedShortcuts'.")
}

$readmeLines = $readmeText -split "\r?\n"
$tableStart = -1
for ($i = 0; $i -lt $readmeLines.Length; $i++) {
    if ($readmeLines[$i].Trim() -eq '| Group | Keys | Action |') {
        $tableStart = $i
        break
    }
}
if ($tableStart -lt 0) {
    $failures.Add("README.md: could not locate '| Group | Keys | Action |' table.")
}
else {
    $rowCount = 0
    for ($i = $tableStart + 2; $i -lt $readmeLines.Length; $i++) {
        $trimmed = $readmeLines[$i].Trim()
        if (-not $trimmed.StartsWith('|', [System.StringComparison]::Ordinal)) { break }
        $rowCount++
    }
    if ($rowCount -ne $expectedShortcuts) {
        $failures.Add("README.md: shortcut table rows ($rowCount) != code ($expectedShortcuts).")
    }
}

# 4. Workflow job timeout-minutes <= 60 check.
$wfDir = Join-Path $RepoRoot '.github' 'workflows'
$wfFiles = @(Get-ChildItem -LiteralPath $wfDir -Filter '*.yml' -File | Sort-Object Name)
foreach ($wf in $wfFiles) {
    $wfText = [System.IO.File]::ReadAllText($wf.FullName, $utf8Strict)
    $timeoutMatches = [regex]::Matches($wfText, '(?m)^\s*timeout-minutes:\s*(\d+)\s*$')
    if ($timeoutMatches.Count -eq 0) {
        $failures.Add("$($wf.Name): missing timeout-minutes declarations.")
        continue
    }
    foreach ($tm in $timeoutMatches) {
        $mins = [int]$tm.Groups[1].Value
        if ($mins -le 0 -or $mins -gt 60) {
            $failures.Add("$($wf.Name): timeout-minutes $mins is outside allowed range 1..60.")
        }
    }
}

if ($failures.Count -gt 0) {
    throw ("Docs parity check FAILED:`n - " + ($failures -join "`n - "))
}

Write-Output "DOCS_PARITY_OK=True schema=$expectedSchema shortcuts=$expectedShortcuts workflows=$($wfFiles.Count) docs=$($docFiles.Count)"
