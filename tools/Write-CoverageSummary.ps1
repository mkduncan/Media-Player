<#
.SYNOPSIS
    Parses Coverlet Cobertura XML coverage output, prints a concise coverage report and lowest-covered
    files table to the job log, and appends a Markdown summary to $env:GITHUB_STEP_SUMMARY when set.
    This script reports coverage only and never acts as a pass/fail gate.
#>
[CmdletBinding()]
param(
    [string]$ResultsDirectory = 'TestResults',
    [int]$LowestFilesCount = 12
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ResultsDirectory)) {
    throw "Test results directory not found: $ResultsDirectory"
}

$coberturaFile = Get-ChildItem -Path $ResultsDirectory -Filter 'coverage.cobertura.xml' -Recurse -File |
    Sort-Object FullName |
    Select-Object -First 1

if (-not $coberturaFile) {
    throw "No coverage.cobertura.xml found under $ResultsDirectory"
}

[xml]$doc = Get-Content -Path $coberturaFile.FullName -Encoding UTF8
$cov = $doc.coverage
if (-not $cov) {
    throw "Invalid Cobertura XML (missing <coverage> root): $($coberturaFile.FullName)"
}

$inv = [System.Globalization.CultureInfo]::InvariantCulture
$linesCovered = [int]$cov.'lines-covered'
$linesValid = [int]$cov.'lines-valid'
$lineRatePct = [double]::Parse($cov.'line-rate', $inv) * 100.0
$branchesCovered = [int]$cov.'branches-covered'
$branchesValid = [int]$cov.'branches-valid'
$branchRatePct = [double]::Parse($cov.'branch-rate', $inv) * 100.0

$solutionLine = ("Coverage summary (solution): Lines {0:F2}% ({1}/{2}), Branches {3:F2}% ({4}/{5})" -f `
    $lineRatePct, $linesCovered, $linesValid, $branchRatePct, $branchesCovered, $branchesValid)
Write-Host $solutionLine
Write-Host ("Source Cobertura XML: {0}" -f $coberturaFile.FullName)

$mdLines = New-Object System.Collections.Generic.List[string]
$mdLines.Add('## Code Coverage Summary (Report Only)')
$mdLines.Add('')
$mdLines.Add(('- **Solution:** **{0:F2}%** lines (`{1}/{2}`), **{3:F2}%** branches (`{4}/{5}`)' -f `
    $lineRatePct, $linesCovered, $linesValid, $branchRatePct, $branchesCovered, $branchesValid))

foreach ($pkg in @($cov.packages.package)) {
    if (-not $pkg) { continue }
    $pkgName = [string]$pkg.name
    $pkgLinePct = [double]::Parse($pkg.'line-rate', $inv) * 100.0
    $pkgBrPct = [double]::Parse($pkg.'branch-rate', $inv) * 100.0
    Write-Host ("  Package {0}: Lines {1:F2}%, Branches {2:F2}%" -f $pkgName, $pkgLinePct, $pkgBrPct)
    $mdLines.Add(('- **Package `{0}`:** {1:F2}% lines, {2:F2}% branches' -f $pkgName, $pkgLinePct, $pkgBrPct))
}

$byFile = @{}
foreach ($pkg in @($cov.packages.package)) {
    if (-not $pkg -or [string]$pkg.name -ne 'MediaPlayer') { continue }
    foreach ($cls in @($pkg.classes.class)) {
        if (-not $cls -or -not $cls.filename) { continue }
        $fileName = [System.IO.Path]::GetFileName([string]$cls.filename)
        if (-not $byFile.ContainsKey($fileName)) {
            $byFile[$fileName] = [pscustomobject]@{
                File = $fileName
                LinesCovered = 0
                LinesValid = 0
                BranchesCovered = 0
                BranchesValid = 0
            }
        }
        $acc = $byFile[$fileName]
        foreach ($line in @($cls.lines.line)) {
            if (-not $line) { continue }
            $acc.LinesValid++
            if ([int]$line.hits -gt 0) {
                $acc.LinesCovered++
            }
            $cc = [string]$line.'condition-coverage'
            if ($cc -match '\((\d+)/(\d+)\)') {
                $acc.BranchesCovered += [int]$Matches[1]
                $acc.BranchesValid += [int]$Matches[2]
            }
        }
    }
}

$ranked = $byFile.Values |
    ForEach-Object {
        $missedLines = $_.LinesValid - $_.LinesCovered
        $missedBranches = $_.BranchesValid - $_.BranchesCovered
        $lp = if ($_.LinesValid -gt 0) { ($_.LinesCovered * 100.0) / $_.LinesValid } else { 100.0 }
        $bp = if ($_.BranchesValid -gt 0) { ($_.BranchesCovered * 100.0) / $_.BranchesValid } else { 100.0 }
        [pscustomobject]@{
            File = $_.File
            MissedLines = $missedLines
            LinePct = $lp
            LinesCovered = $_.LinesCovered
            LinesValid = $_.LinesValid
            MissedBranches = $missedBranches
            BranchPct = $bp
            BranchesCovered = $_.BranchesCovered
            BranchesValid = $_.BranchesValid
        }
    } |
    Sort-Object -Property @(
        @{ Expression = 'MissedLines'; Descending = $true },
        @{ Expression = 'MissedBranches'; Descending = $true },
        @{ Expression = 'File'; Descending = $false }
    ) |
    Select-Object -First ([Math]::Max(1, $LowestFilesCount))

if ($ranked) {
    Write-Host ''
    Write-Host 'Lowest-covered MediaPlayer files (by missed lines):'
    Write-Host ('{0,-34} {1,7} {2,7} {3,11} {4,7} {5,7} {6,11}' -f 'File', 'MissL', 'Line%', 'Lines', 'MissB', 'Br%', 'Branches')
    $mdLines.Add('')
    $mdLines.Add('### Lowest-Covered `MediaPlayer` Files')
    $mdLines.Add('')
    $mdLines.Add('| File | Missed Lines | Line % | Lines | Missed Branches | Branch % | Branches |')
    $mdLines.Add('| --- | ---: | ---: | ---: | ---: | ---: | ---: |')

    foreach ($row in $ranked) {
        Write-Host ('{0,-34} {1,7} {2,6:F1}% {3,11} {4,7} {5,6:F1}% {6,11}' -f `
            $row.File,
            $row.MissedLines,
            $row.LinePct,
            ("{0}/{1}" -f $row.LinesCovered, $row.LinesValid),
            $row.MissedBranches,
            $row.BranchPct,
            ("{0}/{1}" -f $row.BranchesCovered, $row.BranchesValid))
        $mdLines.Add(('| `{0}` | {1} | {2:F1}% | {3}/{4} | {5} | {6:F1}% | {7}/{8} |' -f `
            $row.File,
            $row.MissedLines,
            $row.LinePct,
            $row.LinesCovered,
            $row.LinesValid,
            $row.MissedBranches,
            $row.BranchPct,
            $row.BranchesCovered,
            $row.BranchesValid))
    }
}

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
    ($mdLines -join "`n") + "`n" | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Encoding utf8 -Append
}
