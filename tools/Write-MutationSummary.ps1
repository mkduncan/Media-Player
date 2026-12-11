<#
.SYNOPSIS
    Parses Stryker.NET mutation-report.json output, prints a concise mutation score table and
    surviving/uncovered mutants list to stdout, and appends a Markdown summary to $env:GITHUB_STEP_SUMMARY.
    Report-only; never fails based on mutation score.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReportDirectory,

    [string]$SuiteName = 'Stryker.NET Mutation Report',

    [int]$MaxSurvivedToList = 60
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ReportDirectory)) {
    throw "Mutation report directory not found: $ReportDirectory"
}

$reportFile = Get-ChildItem -Path $ReportDirectory -Filter 'mutation-report.json' -Recurse -File |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1

if (-not $reportFile) {
    throw "No mutation-report.json found under $ReportDirectory"
}

$report = Get-Content -Path $reportFile.FullName -Encoding UTF8 -Raw | ConvertFrom-Json

$totalKilled = 0
$totalTimeout = 0
$totalSurvived = 0
$totalNoCoverage = 0
$totalIgnored = 0
$totalCompileError = 0

$fileRows = New-Object System.Collections.Generic.List[object]
$survivedList = New-Object System.Collections.Generic.List[object]

if ($report.files) {
    foreach ($prop in $report.files.PSObject.Properties) {
        $filePath = [string]$prop.Name
        $fileObj = $prop.Value
        $killed = 0; $timeout = 0; $survived = 0; $noCov = 0; $ignored = 0; $compileErr = 0

        foreach ($m in @($fileObj.mutants)) {
            if (-not $m) { continue }
            $status = [string]$m.status
            switch ($status) {
                'Killed' { $killed++ }
                'Timeout' { $timeout++ }
                'Survived' {
                    $survived++
                    $line = if ($m.location -and $m.location.start) { [int]$m.location.start.line } else { 0 }
                    $survivedList.Add([pscustomobject]@{
                        File = [System.IO.Path]::GetFileName($filePath)
                        Line = $line
                        Mutator = [string]$m.mutatorName
                        Replacement = ([string]$m.replacement -replace '\r?\n', ' ')
                        Status = 'Survived'
                    })
                }
                'NoCoverage' {
                    $noCov++
                    $line = if ($m.location -and $m.location.start) { [int]$m.location.start.line } else { 0 }
                    $survivedList.Add([pscustomobject]@{
                        File = [System.IO.Path]::GetFileName($filePath)
                        Line = $line
                        Mutator = [string]$m.mutatorName
                        Replacement = ([string]$m.replacement -replace '\r?\n', ' ')
                        Status = 'NoCoverage'
                    })
                }
                'Ignored' { $ignored++ }
                'CompileError' { $compileErr++ }
                default { }
            }
        }

        $totalKilled += $killed
        $totalTimeout += $timeout
        $totalSurvived += $survived
        $totalNoCoverage += $noCov
        $totalIgnored += $ignored
        $totalCompileError += $compileErr

        $detected = $killed + $timeout
        $undetected = $survived + $noCov
        $valid = $detected + $undetected
        if ($valid -eq 0) { continue }
        $score = ($detected * 100.0) / $valid

        $fileRows.Add([pscustomobject]@{
            File = [System.IO.Path]::GetFileName($filePath)
            Score = $score
            Killed = $killed
            Timeout = $timeout
            Survived = $survived
            NoCoverage = $noCov
            Ignored = $ignored
            Valid = $valid
        })
    }
}

$allDetected = $totalKilled + $totalTimeout
$allUndetected = $totalSurvived + $totalNoCoverage
$allValid = $allDetected + $allUndetected
$overallScore = if ($allValid -gt 0) { ($allDetected * 100.0) / $allValid } else { 100.0 }

Write-Host ("{0}: {1:F2}% ({2}/{3} detected; killed={4}, timeout={5}, survived={6}, noCov={7}, ignored={8}, compileErr={9})" -f `
    $SuiteName, $overallScore, $allDetected, $allValid, $totalKilled, $totalTimeout, $totalSurvived, $totalNoCoverage, $totalIgnored, $totalCompileError)
Write-Host ("Source JSON: {0}" -f $reportFile.FullName)
Write-Host ''
Write-Host ('{0,-30} {1,8} {2,7} {3,7} {4,8} {5,6}' -f 'File', 'Score%', 'Killed', 'Timeout', 'Survived', 'NoCov')
foreach ($row in ($fileRows | Sort-Object File)) {
    Write-Host ('{0,-30} {1,7:F2}% {2,7} {3,7} {4,8} {5,6}' -f `
        $row.File, $row.Score, $row.Killed, $row.Timeout, $row.Survived, $row.NoCoverage)
}

if ($survivedList.Count -gt 0) {
    Write-Host ''
    Write-Host ("Undetected mutants (showing up to {0} of {1}):" -f $MaxSurvivedToList, $survivedList.Count)
    foreach ($s in ($survivedList | Sort-Object File, Line | Select-Object -First $MaxSurvivedToList)) {
        $rep = $s.Replacement
        if ($rep.Length -gt 80) { $rep = $rep.Substring(0, 77) + '...' }
        Write-Host ("  [{0}] {1}:{2} ({3}) -> {4}" -f $s.Status, $s.File, $s.Line, $s.Mutator, $rep)
    }
}

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
    $md = New-Object System.Collections.Generic.List[string]
    $md.Add("## $SuiteName")
    $md.Add('')
    $md.Add(('- **Mutation score:** **{0:F2}%** (`{1}/{2}` valid mutants detected: {3} killed, {4} timeout, {5} survived, {6} no-coverage, {7} ignored)' -f `
        $overallScore, $allDetected, $allValid, $totalKilled, $totalTimeout, $totalSurvived, $totalNoCoverage, $totalIgnored))
    $md.Add('')
    $md.Add('| File | Score % | Killed | Timeout | Survived | No Coverage | Valid |')
    $md.Add('| --- | ---: | ---: | ---: | ---: | ---: | ---: |')
    foreach ($row in ($fileRows | Sort-Object File)) {
        $md.Add(('| `{0}` | {1:F2}% | {2} | {3} | {4} | {5} | {6} |' -f `
            $row.File, $row.Score, $row.Killed, $row.Timeout, $row.Survived, $row.NoCoverage, $row.Valid))
    }
    ($md -join "`n") + "`n" | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Encoding utf8 -Append
}
