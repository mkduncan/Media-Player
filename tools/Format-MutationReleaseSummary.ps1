<#
.SYNOPSIS
    Aggregates Stryker.NET mutation-report.json files across downloaded mutation artifacts and prints a
    single-line report-only summary string suitable for Get-ReleaseNotes.ps1 -MutationSummary.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactsRoot,

    [string]$RunUrl = ''
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ArtifactsRoot)) {
    throw "Mutation artifacts directory not found: $ArtifactsRoot"
}

$reports = @(Get-ChildItem -Path $ArtifactsRoot -Filter 'mutation-report.json' -Recurse -File)
if ($reports.Count -eq 0) {
    throw "No mutation-report.json files found under $ArtifactsRoot"
}

$totalDetected = 0
$totalValid = 0
$dbDetected = 0
$dbValid = 0
$mutatedFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($rf in $reports) {
    $json = Get-Content -Path $rf.FullName -Encoding UTF8 -Raw | ConvertFrom-Json
    if (-not $json.files) { continue }
    foreach ($prop in $json.files.PSObject.Properties) {
        $fileName = [System.IO.Path]::GetFileName([string]$prop.Name)
        $det = 0
        $val = 0
        foreach ($m in @($prop.Value.mutants)) {
            if (-not $m) { continue }
            $st = [string]$m.status
            if ($st -eq 'Killed' -or $st -eq 'Timeout') {
                $det++
                $val++
            }
            elseif ($st -eq 'Survived' -or $st -eq 'NoCoverage') {
                $val++
            }
        }
        if ($val -eq 0) { continue }
        [void]$mutatedFiles.Add($fileName)
        $totalDetected += $det
        $totalValid += $val
        if ($fileName -eq 'PlaylistDatabase.cs') {
            $dbDetected += $det
            $dbValid += $val
        }
    }
}

if ($totalValid -eq 0) {
    throw "No valid mutants found across mutation reports under $ArtifactsRoot"
}

$overallPct = ($totalDetected * 100.0) / $totalValid
$dbPart = if ($dbValid -gt 0) {
    $dbPct = ($dbDetected * 100.0) / $dbValid
    [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '; `PlaylistDatabase.cs` {0:F2}% ({1}/{2})', $dbPct, $dbDetected, $dbValid)
} else { '' }
$urlPart = if (-not [string]::IsNullOrWhiteSpace($RunUrl)) { " ($RunUrl)" } else { '' }

Write-Output ([string]::Format([System.Globalization.CultureInfo]::InvariantCulture,
    'Mutation testing (report-only, {0} files): {1:F2}% ({2}/{3} detected{4}){5}',
    $mutatedFiles.Count, $overallPct, $totalDetected, $totalValid, $dbPart, $urlPart))
