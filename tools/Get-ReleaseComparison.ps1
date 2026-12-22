<#
.SYNOPSIS
    Generates a Markdown comparison and JSON manifest comparing the current release
    candidate against the latest published GitHub release (tests, line coverage,
    branch coverage, mutation score killed, and win-x64 zip size).
#>
[CmdletBinding()]
param(
    [string]$Repository = '',

    [string]$PreviousReleaseJsonPath = '',

    [string]$ExcludeTag = '',

    [Parameter(Mandatory = $true)]
    [string]$TestSummary,

    [Parameter(Mandatory = $true)]
    [string]$CoverageSummary,

    [Parameter(Mandatory = $true)]
    [string]$MutationSummary,

    [Parameter(Mandatory = $true)]
    [int64]$ZipBytes,

    [Parameter(Mandatory = $true)]
    [string]$OutMarkdownPath,

    [Parameter(Mandatory = $true)]
    [string]$OutJsonPath,

    [string]$PreviousTestSummary = '',

    [string]$PreviousCoverageSummary = '',

    [string]$BaselineMutationKilledPcts = ''
)

$ErrorActionPreference = 'Stop'
$inv = [System.Globalization.CultureInfo]::InvariantCulture
$utf8NoBom = New-Object System.Text.UTF8Encoding ($false)
$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)

if ($ZipBytes -le 0) {
    throw "ZipBytes must be positive (got $ZipBytes)."
}

# Load releases (offline JSON object/array or GitHub API)
$candidates = New-Object System.Collections.Generic.List[object]
if (-not [string]::IsNullOrWhiteSpace($PreviousReleaseJsonPath)) {
    if (-not (Test-Path -LiteralPath $PreviousReleaseJsonPath)) {
        throw "PreviousReleaseJsonPath not found: '$PreviousReleaseJsonPath'."
    }
    $rawJson = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $PreviousReleaseJsonPath).Path, $utf8Strict)
    $parsed = $rawJson | ConvertFrom-Json
    if ($parsed -is [System.Array]) {
        foreach ($item in $parsed) {
            if ($null -ne $item) { $candidates.Add($item) }
        }
    }
    elseif ($null -ne $parsed) {
        $candidates.Add($parsed)
    }
}
else {
    if ([string]::IsNullOrWhiteSpace($Repository)) {
        throw "Either -Repository or -PreviousReleaseJsonPath is required."
    }
    $raw = & gh api "repos/$Repository/releases?per_page=30" 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to fetch releases from $Repository (exit $LASTEXITCODE): $raw"
    }
    $parsed = ($raw | Out-String) | ConvertFrom-Json
    if ($parsed -is [System.Array]) {
        foreach ($item in $parsed) {
            if ($null -ne $item) { $candidates.Add($item) }
        }
    }
    elseif ($null -ne $parsed) {
        $candidates.Add($parsed)
    }
}

$excludeTrim = if ($null -ne $ExcludeTag) { $ExcludeTag.Trim() } else { '' }
$published = New-Object System.Collections.Generic.List[object]
foreach ($rel in $candidates) {
    if ($rel.draft -eq $true -or $rel.prerelease -eq $true) { continue }
    $tag = [string]$rel.tag_name
    if ([string]::IsNullOrWhiteSpace($tag)) { continue }
    if (-not [string]::IsNullOrWhiteSpace($excludeTrim) -and $tag -eq $excludeTrim) { continue }
    $published.Add($rel)
}

if ($published.Count -eq 0) {
    throw "No eligible published release found to compare against."
}

$prev = $published | Sort-Object -Property @{
    Expression = {
        $pub = [string]$_.published_at
        if (-not [string]::IsNullOrWhiteSpace($pub)) {
            return [DateTimeOffset]::Parse($pub, $inv).UtcDateTime
        }
        return [DateTime]::MinValue
    }
    Descending = $true
} | Select-Object -First 1

$prevTag = [string]$prev.tag_name
$prevBody = [string]$prev.body
if ([string]::IsNullOrWhiteSpace($prevBody)) {
    throw "Published release '$prevTag' has an empty body."
}

function Parse-TestMetrics([string]$Text, [string]$Label, [bool]$PreferFullSuite) {
    if ($PreferFullSuite) {
        $m = [regex]::Match($Text, 'Full unfiltered xUnit suite \(`(\d+)/(\d+)\s+passed')
        if ($m.Success) {
            return [pscustomobject]@{ Passed = [int]$m.Groups[1].Value; Total = [int]$m.Groups[2].Value }
        }
    }
    $m2 = [regex]::Match($Text, '(\d+)/(\d+)\s+passed')
    if (-not $m2.Success) {
        throw "Could not parse test counts from $Label."
    }
    return [pscustomobject]@{ Passed = [int]$m2.Groups[1].Value; Total = [int]$m2.Groups[2].Value }
}

function Parse-CoverageMetrics([string]$Text, [string]$Label) {
    $m = [regex]::Match($Text, 'Coverage summary \(solution\):\s*Lines\s+(\d+\.\d+)%\s*\((\d+)/(\d+)\),\s*Branches\s+(\d+\.\d+)%\s*\((\d+)/(\d+)\)')
    if (-not $m.Success) {
        throw "Could not parse solution coverage summary from $Label."
    }
    return [pscustomobject]@{
        LinePct = [double]::Parse($m.Groups[1].Value, $inv)
        LineCov = [int]$m.Groups[2].Value
        LineTot = [int]$m.Groups[3].Value
        BranchPct = [double]::Parse($m.Groups[4].Value, $inv)
        BranchCov = [int]$m.Groups[5].Value
        BranchTot = [int]$m.Groups[6].Value
    }
}

function Parse-MutationMetrics([string]$Text, [string]$Label) {
    $m = [regex]::Match($Text, 'Mutation testing \(report-only,\s*\d+\s*files\):\s*(\d+\.\d+)%\s*killed\s*\((\d+)/(\d+)')
    if (-not $m.Success) {
        throw "Could not parse mutation score (killed) summary from $Label."
    }
    return [pscustomobject]@{
        KilledPct = [double]::Parse($m.Groups[1].Value, $inv)
        Killed = [int]$m.Groups[2].Value
        Total = [int]$m.Groups[3].Value
    }
}

function Format-SignedInt([int64]$Value) {
    if ($Value -ge 0) {
        return "+$($Value.ToString($inv))"
    }
    return $Value.ToString($inv)
}

function Format-SignedPp([double]$Value) {
    $rounded = [Math]::Round($Value, 2)
    if ($rounded -eq 0.0) { $rounded = 0.0 }
    if ($rounded -ge 0.0) {
        return "+$($rounded.ToString('F2', $inv)) pp"
    }
    return "$($rounded.ToString('F2', $inv)) pp"
}

if (-not [string]::IsNullOrWhiteSpace($PreviousTestSummary)) {
    $prevTests = Parse-TestMetrics -Text $PreviousTestSummary -Label "previous CI TestSummary" -PreferFullSuite $false
}
else {
    $prevTests = Parse-TestMetrics -Text $prevBody -Label "release '$prevTag'" -PreferFullSuite $true
}
$currTests = Parse-TestMetrics -Text $TestSummary -Label "current TestSummary" -PreferFullSuite $false

if (-not [string]::IsNullOrWhiteSpace($PreviousCoverageSummary)) {
    $prevCov = Parse-CoverageMetrics -Text $PreviousCoverageSummary -Label "previous CI CoverageSummary"
}
else {
    $prevCov = Parse-CoverageMetrics -Text $prevBody -Label "release '$prevTag'"
}
$currCov = Parse-CoverageMetrics -Text $CoverageSummary -Label "current CoverageSummary"

$prevMut = Parse-MutationMetrics -Text $prevBody -Label "release '$prevTag'"
$currMut = Parse-MutationMetrics -Text $MutationSummary -Label "current MutationSummary"

$baselineMutPcts = New-Object System.Collections.Generic.List[double]
if (-not [string]::IsNullOrWhiteSpace($BaselineMutationKilledPcts)) {
    foreach ($tok in ($BaselineMutationKilledPcts -split '[,;\s]+')) {
        $trimmed = $tok.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        $baselineMutPcts.Add([double]::Parse($trimmed, $inv))
    }
}

$prevZipAsset = $null
if ($null -ne $prev.assets) {
    foreach ($asset in $prev.assets) {
        if ($null -ne $asset -and [string]$asset.name -like 'MediaPlayer-*-win-x64.zip') {
            $prevZipAsset = $asset
            break
        }
    }
}
if (-not $prevZipAsset) {
    throw "Could not find MediaPlayer-*-win-x64.zip asset on release '$prevTag'."
}
$prevZipBytes = [int64]$prevZipAsset.size
if ($prevZipBytes -le 0) {
    throw "Previous release '$prevTag' zip asset has invalid size: $prevZipBytes."
}

$metrics = New-Object System.Collections.Generic.List[object]

# 1. Tests
$testReg = ($currTests.Passed -lt $prevTests.Passed) -or ($currTests.Total -lt $prevTests.Total)
$testDelta = $currTests.Passed - $prevTests.Passed
$testSuffix = if ($testReg) { ', regression' } else { '' }
$testLine = "- **Tests:** ``$($currTests.Passed)/$($currTests.Total)`` vs ``$($prevTests.Passed)/$($prevTests.Total)`` (``$(Format-SignedInt $testDelta)``$testSuffix)"
$metrics.Add([pscustomobject]@{
    key = 'tests'
    label = 'Tests'
    current = "$($currTests.Passed)/$($currTests.Total)"
    previous = "$($prevTests.Passed)/$($prevTests.Total)"
    isRegression = [bool]$testReg
    markdownLine = $testLine
})

# 2. Line coverage
$lineDiff = [Math]::Round($currCov.LinePct, 2) - [Math]::Round($prevCov.LinePct, 2)
$lineReg = [Math]::Round($currCov.LinePct, 2) -lt [Math]::Round($prevCov.LinePct, 2)
$lineSuffix = if ($lineReg) { ', regression' } else { '' }
$lineLine = "- **Line coverage:** ``$($currCov.LinePct.ToString('F2', $inv))%`` (``$($currCov.LineCov)/$($currCov.LineTot)``) vs ``$($prevCov.LinePct.ToString('F2', $inv))%`` (``$($prevCov.LineCov)/$($prevCov.LineTot)``) (``$(Format-SignedPp $lineDiff)``$lineSuffix)"
$metrics.Add([pscustomobject]@{
    key = 'line_coverage'
    label = 'Line coverage'
    current = "$($currCov.LinePct.ToString('F2', $inv))%"
    previous = "$($prevCov.LinePct.ToString('F2', $inv))%"
    isRegression = [bool]$lineReg
    markdownLine = $lineLine
})

# 3. Branch coverage
$branchDiff = [Math]::Round($currCov.BranchPct, 2) - [Math]::Round($prevCov.BranchPct, 2)
$branchReg = [Math]::Round($currCov.BranchPct, 2) -lt [Math]::Round($prevCov.BranchPct, 2)
$branchSuffix = if ($branchReg) { ', regression' } else { '' }
$branchLine = "- **Branch coverage:** ``$($currCov.BranchPct.ToString('F2', $inv))%`` (``$($currCov.BranchCov)/$($currCov.BranchTot)``) vs ``$($prevCov.BranchPct.ToString('F2', $inv))%`` (``$($prevCov.BranchCov)/$($prevCov.BranchTot)``) (``$(Format-SignedPp $branchDiff)``$branchSuffix)"
$metrics.Add([pscustomobject]@{
    key = 'branch_coverage'
    label = 'Branch coverage'
    current = "$($currCov.BranchPct.ToString('F2', $inv))%"
    previous = "$($prevCov.BranchPct.ToString('F2', $inv))%"
    isRegression = [bool]$branchReg
    markdownLine = $branchLine
})

# 4. Mutation score (killed)
$currMutRounded = [Math]::Round($currMut.KilledPct, 2)
$prevMutRounded = [Math]::Round($prevMut.KilledPct, 2)
$mutDiff = $currMutRounded - $prevMutRounded
$mutTotDelta = $currMut.Total - $prevMut.Total
$mutReg = $currMutRounded -lt $prevMutRounded
$mutWithinVariation = $false
$mutRangeNote = ''
$mutRangeText = ''
if ($baselineMutPcts.Count -ge 2) {
    $mutMin = [Math]::Round(($baselineMutPcts | Measure-Object -Minimum).Minimum, 2)
    $mutMax = [Math]::Round(($baselineMutPcts | Measure-Object -Maximum).Maximum, 2)
    $mutRangeText = "$($mutMin.ToString('F2', $inv))%-$($mutMax.ToString('F2', $inv))%"
    $mutRangeNote = "; last $($baselineMutPcts.Count) released baseline runs: $mutRangeText"
    if ($mutReg -and $currMutRounded -ge $mutMin) {
        $mutWithinVariation = $true
        $mutReg = $false
    }
}
$mutSuffix = if ($mutReg) { ', regression' } elseif ($mutWithinVariation) { ', run-to-run variation' } else { '' }
$mutLine = "- **Mutation score (killed):** ``$($currMut.KilledPct.ToString('F2', $inv))%`` (``$($currMut.Killed)/$($currMut.Total)``) vs ``$($prevMut.KilledPct.ToString('F2', $inv))%`` (``$($prevMut.Killed)/$($prevMut.Total)``) (``$(Format-SignedPp $mutDiff)``, ``$(Format-SignedInt $mutTotDelta)`` total mutants$mutRangeNote$mutSuffix)"
$metrics.Add([pscustomobject]@{
    key = 'mutation_killed'
    label = 'Mutation score (killed)'
    current = "$($currMut.KilledPct.ToString('F2', $inv))%"
    previous = "$($prevMut.KilledPct.ToString('F2', $inv))%"
    isRegression = [bool]$mutReg
    withinVariation = [bool]$mutWithinVariation
    recentRange = $mutRangeText
    markdownLine = $mutLine
})

# 5. Zip size (win-x64)
$zipDelta = $ZipBytes - $prevZipBytes
$zipReg = $ZipBytes -gt $prevZipBytes
$zipSuffix = if ($zipReg) { ', regression' } else { '' }
$zipLine = "- **Zip size (``win-x64``):** ``$($ZipBytes.ToString('N0', $inv))`` bytes vs ``$($prevZipBytes.ToString('N0', $inv))`` bytes (``$(Format-SignedInt $zipDelta)`` bytes$zipSuffix)"
$metrics.Add([pscustomobject]@{
    key = 'zip_size'
    label = 'Zip size (`win-x64`)'
    current = "$ZipBytes"
    previous = "$prevZipBytes"
    isRegression = [bool]$zipReg
    markdownLine = $zipLine
})

$regLabels = @($metrics | Where-Object { $_.isRegression } | ForEach-Object { $_.label })
$regKeys = @($metrics | Where-Object { $_.isRegression } | ForEach-Object { $_.key })
$heading = "### Comparison with $prevTag"

$mdLines = New-Object System.Collections.Generic.List[string]
$mdLines.Add($heading)
$mdLines.Add('')
$mdLines.Add("Measured against published release ``$prevTag`` (CI vs CI):")
$mdLines.Add('')
foreach ($m in $metrics) {
    $mdLines.Add($m.markdownLine)
}
$mdLines.Add('')
if ($regLabels.Count -gt 0) {
    $mdLines.Add("Measured regressions against ``$prevTag``: $($regLabels -join ', ').")
}
else {
    $mdLines.Add("No measured regressions against ``$prevTag``.")
}
$markdown = ($mdLines -join "`n") + "`n"

$mdDir = Split-Path -Parent $OutMarkdownPath
if (-not [string]::IsNullOrWhiteSpace($mdDir)) {
    New-Item -ItemType Directory -Force -Path $mdDir | Out-Null
}
[System.IO.File]::WriteAllText($OutMarkdownPath, $markdown, $utf8NoBom)

$manifest = [pscustomobject]@{
    previousTag = $prevTag
    heading = $heading
    regressionCount = $regLabels.Count
    metrics = $metrics.ToArray()
}
$jsonDir = Split-Path -Parent $OutJsonPath
if (-not [string]::IsNullOrWhiteSpace($jsonDir)) {
    New-Item -ItemType Directory -Force -Path $jsonDir | Out-Null
}
$jsonText = ($manifest | ConvertTo-Json -Depth 6) -replace "`r?`n", "`n"
[System.IO.File]::WriteAllText($OutJsonPath, ($jsonText.TrimEnd() + "`n"), $utf8NoBom)

$regList = if ($regKeys.Count -gt 0) { $regKeys -join ',' } else { 'none' }
Write-Host "RELEASE_COMPARISON_OK=True previous=$prevTag regressions=$($regLabels.Count) metrics=$regList"
