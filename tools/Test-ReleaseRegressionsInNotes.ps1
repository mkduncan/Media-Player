<#
.SYNOPSIS
    Verifies that generated release notes include the exact comparison heading
    and every metric line (including every measured regression) from the
    comparison manifest produced by Get-ReleaseComparison.ps1.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NotesPath,

    [Parameter(Mandatory = $true)]
    [string]$ComparisonJsonPath
)

$ErrorActionPreference = 'Stop'
$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)

if ([string]::IsNullOrWhiteSpace($NotesPath) -or -not (Test-Path -LiteralPath $NotesPath)) {
    throw "Release notes file not found: '$NotesPath'."
}
if ([string]::IsNullOrWhiteSpace($ComparisonJsonPath) -or -not (Test-Path -LiteralPath $ComparisonJsonPath)) {
    throw "Comparison manifest JSON not found: '$ComparisonJsonPath'."
}

$notesText = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $NotesPath).Path, $utf8Strict)
$notesText = $notesText -replace "`r?`n", "`n"
$notesLines = $notesText -split "`n"
$trimmedLineSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
foreach ($ln in $notesLines) {
    [void]$trimmedLineSet.Add($ln.Trim())
}

$jsonText = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $ComparisonJsonPath).Path, $utf8Strict)
$comparison = $jsonText | ConvertFrom-Json

$heading = ([string]$comparison.heading).Trim()
if ([string]::IsNullOrWhiteSpace($heading)) {
    throw "Comparison manifest '$ComparisonJsonPath' is missing 'heading'."
}

$failures = New-Object System.Collections.Generic.List[string]
if (-not $trimmedLineSet.Contains($heading)) {
    $failures.Add("Missing comparison heading '$heading' in '$NotesPath'.")
}

$metrics = @($comparison.metrics)
if ($metrics.Count -eq 0) {
    throw "Comparison manifest '$ComparisonJsonPath' contains no metrics."
}

$regKeys = New-Object System.Collections.Generic.List[string]
foreach ($m in $metrics) {
    $key = [string]$m.key
    $label = [string]$m.label
    $expectedLine = ([string]$m.markdownLine).Trim()
    $isReg = [bool]$m.isRegression
    if ($isReg) {
        $regKeys.Add($key)
    }
    if ([string]::IsNullOrWhiteSpace($expectedLine)) {
        $failures.Add("Metric '$key' ($label) has an empty markdownLine in comparison manifest.")
        continue
    }
    if (-not $trimmedLineSet.Contains($expectedLine)) {
        $kind = if ($isReg) { 'regression' } else { 'comparison' }
        $failures.Add("Missing $kind line for metric '$key' ($label): '$expectedLine'")
        continue
    }
    if ($isReg -and $expectedLine -notmatch '(?i)regression') {
        $failures.Add("Regression metric '$key' ($label) line does not contain the word 'regression': '$expectedLine'")
    }
}

if ($failures.Count -gt 0) {
    throw ("Release regressions check FAILED for '$NotesPath':`n - " + ($failures -join "`n - "))
}

$regList = if ($regKeys.Count -gt 0) { $regKeys -join ',' } else { 'none' }
Write-Host "RELEASE_REGRESSIONS_VERIFIED=True previous=$($comparison.previousTag) regressions=$($regKeys.Count) metrics=$regList"
