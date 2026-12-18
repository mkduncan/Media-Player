<#
.SYNOPSIS
    Validates a release-notes Markdown file before publishing:
    - strict UTF-8 decoding (rejects invalid byte sequences);
    - rejects ASCII/C1 control characters (including tabs, NUL, vertical tab, ESC; allows LF/CR);
    - rejects Unicode replacement character (U+FFFD), common UTF-8-as-Windows-1252 mojibake
      sequences, and literal caret-escaped NUL/ESC artifacts (^@, ^[);
    - optionally verifies every cited GitHub Actions workflow run (both full URLs and bare
      run IDs referenced in text) completed with conclusion 'success' (skipping -CurrentRunId).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Path,

    [switch]$AllowTabs,

    [switch]$CheckCitedRuns,

    [string]$Repository = '',

    [string]$CurrentRunId = '',

    [string]$RunStatusJsonPath = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
    throw "Release notes file not found: '$Path'."
}

$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)
try {
    $text = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).Path, $utf8Strict)
}
catch [System.Text.DecoderFallbackException] {
    throw "Release notes '$Path' contains invalid UTF-8 bytes: $($_.Exception.Message)"
}

if ([string]::IsNullOrWhiteSpace($text)) {
    throw "Release notes '$Path' is empty."
}

$failures = New-Object System.Collections.Generic.List[string]

function Format-Location([string]$Content, [int]$Index) {
    $prefix = $Content.Substring(0, $Index)
    $line = ($prefix -split "`n").Count
    $lastNl = $prefix.LastIndexOf([char]10)
    $col = if ($lastNl -lt 0) { $Index + 1 } else { $Index - $lastNl }
    $start = [Math]::Max(0, $Index - 20)
    $len = [Math]::Min($Content.Length - $start, 48)
    $raw = $Content.Substring($start, $len)
    $safe = [regex]::Replace($raw, '[\x00-\x1F\x7F]', { param($m) '<0x{0:X2}>' -f [int][char]$m.Value[0] })
    return "line $line col $col (offset $Index): ...$safe..."
}

# 1. Control characters (C0 except CR/LF, optional TAB; DEL 0x7F; C1 U+0080..U+009F)
for ($i = 0; $i -lt $text.Length; $i++) {
    $code = [int][char]$text[$i]
    if ($code -eq 0x0A -or $code -eq 0x0D) { continue }
    if ($code -eq 0x09 -and $AllowTabs) { continue }
    if (($code -lt 0x20) -or ($code -ge 0x7F -and $code -le 0x9F)) {
        $failures.Add(("Control character U+{0:X4} at {1}" -f $code, (Format-Location $text $i)))
        if ($failures.Count -ge 20) { break }
    }
}

# 2. Unicode replacement character U+FFFD
for ($i = 0; $i -lt $text.Length; $i++) {
    if ([int][char]$text[$i] -eq 0xFFFD) {
        $failures.Add(("Unicode replacement character U+FFFD at {0}" -f (Format-Location $text $i)))
        if ($failures.Count -ge 25) { break }
    }
}

# 3. Common UTF-8-as-Windows-1252 / Latin-1 mojibake (constructed via codepoints to keep script pure ASCII)
$cACirc = [char]0x00E2
$cEuro  = [char]0x20AC
$cATilde = [char]0x00C3
$cACap  = [char]0x00C2
$cDagger = [char]0x2020
$mojiSequences = @(
    "$cACirc$cEuro$([char]0x2014)", # em-dash mojibake
    "$cACirc$cEuro$([char]0x2013)", # en-dash mojibake
    "$cACirc$cEuro$([char]0x2019)", # right single quote mojibake
    "$cACirc$cEuro$([char]0x2018)", # left single quote mojibake
    "$cACirc$cEuro$([char]0x201C)", # left double quote mojibake
    "$cACirc$cEuro$([char]0x201D)", # right double quote mojibake
    "$cACirc$cEuro$([char]0x2026)", # ellipsis mojibake
    "$cACirc$cEuro$([char]0x2022)", # bullet mojibake
    "$cACirc$cDagger",              # arrow mojibake prefix
    "$cACap$([char]0x00B7)",        # middle dot mojibake
    "$cACap$([char]0x00A0)",        # nbsp mojibake
    "$cACap$([char]0x00B1)",        # plus-minus mojibake
    "$cACap$([char]0x00D7)",        # times mojibake
    "$cATilde$([char]0x0097)",      # times mojibake (C3 97)
    "$cATilde$([char]0x00A9)",      # e-acute mojibake
    "$cATilde$([char]0x00A8)",      # e-grave mojibake
    "$cATilde$([char]0x00A0)"       # a-grave mojibake
)
foreach ($seq in $mojiSequences) {
    $idx = $text.IndexOf($seq, [System.StringComparison]::Ordinal)
    if ($idx -ge 0) {
        $hex = (($seq.ToCharArray() | ForEach-Object { 'U+{0:X4}' -f [int]$_ }) -join ' ')
        $failures.Add("Suspected mojibake sequence ($hex) at $(Format-Location $text $idx)")
    }
}

# 4. Literal caret-escaped control artifacts (e.g. ^@ from PowerShell backtick-0 NUL)
foreach ($m in [regex]::Matches($text, '\^(?:@|\[)')) {
    $failures.Add("Literal caret-escaped control sequence '$($m.Value)' at $(Format-Location $text $m.Index)")
}

# 5. Optional verification that every cited workflow run succeeded
if ($CheckCitedRuns) {
    $citedIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

    # Full URLs: .../actions/runs/<id>
    foreach ($m in [regex]::Matches($text, '/actions/runs/(\d{8,14})\b')) {
        [void]$citedIds.Add($m.Groups[1].Value)
    }
    # Bare run IDs next to run/CI/CodeQL/Mutation/Release labels (with optional backticks)
    foreach ($m in [regex]::Matches($text, '(?i)\b(?:run|runs|CI|CodeQL|Mutation|Release)\s+`?(\d{9,14})`?\b')) {
        [void]$citedIds.Add($m.Groups[1].Value)
    }

    if ($citedIds.Count -gt 0) {
        $offlineMap = $null
        if (-not [string]::IsNullOrWhiteSpace($RunStatusJsonPath)) {
            if (-not (Test-Path -LiteralPath $RunStatusJsonPath)) {
                throw "Run status map file not found: '$RunStatusJsonPath'."
            }
            $parsedMap = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $RunStatusJsonPath).Path, $utf8Strict) | ConvertFrom-Json
            $offlineMap = @{}
            foreach ($prop in $parsedMap.PSObject.Properties) {
                $offlineMap[[string]$prop.Name] = [string]$prop.Value
            }
        }
        elseif ([string]::IsNullOrWhiteSpace($Repository)) {
            throw "-Repository or -RunStatusJsonPath is required when -CheckCitedRuns is specified."
        }

        foreach ($rid in ($citedIds | Sort-Object)) {
            if (-not [string]::IsNullOrWhiteSpace($CurrentRunId) -and $rid -eq $CurrentRunId.Trim()) {
                Write-Host "  SKIP cited run $rid (current release workflow run)"
                continue
            }
            if ($null -ne $offlineMap) {
                if (-not $offlineMap.ContainsKey($rid)) {
                    $failures.Add("Cited run $rid was not found in run status map.")
                }
                elseif ($offlineMap[$rid] -ne 'completed/success') {
                    $failures.Add("Cited run $rid has status '$($offlineMap[$rid])' (expected 'completed/success').")
                }
                else {
                    Write-Host "  OK cited run $rid (completed/success, offline map)"
                }
            }
            else {
                $raw = gh api "repos/$Repository/actions/runs/$rid" 2>&1
                if ($LASTEXITCODE -ne 0) {
                    $failures.Add("Cited run $rid could not be fetched from ${Repository}: $raw")
                    continue
                }
                $obj = ($raw | Out-String) | ConvertFrom-Json
                $state = "$($obj.status)/$($obj.conclusion)"
                if ($obj.status -ne 'completed' -or $obj.conclusion -ne 'success') {
                    $failures.Add("Cited run $rid ($($obj.name)) has status '$state' (expected 'completed/success') - $($obj.html_url)")
                }
                else {
                    Write-Host "  OK cited run $rid ($($obj.name), completed/success, sha=$($obj.head_sha))"
                }
            }
        }
    }
}

if ($failures.Count -gt 0) {
    throw ("Release notes validation FAILED for '${Path}':`n - " + ($failures -join "`n - "))
}

Write-Host "RELEASE_NOTES_TEXT_OK=True path=$Path chars=$($text.Length)"
