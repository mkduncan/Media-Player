<#
.SYNOPSIS
    Aggregates Stryker.NET mutation-report.json files across downloaded mutation artifacts and prints a
    single-line report-only summary string suitable for Get-ReleaseNotes.ps1 -MutationSummary.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactsRoot,

    [string]$RunUrl = '',

    [int]$MinReports = 1
)

$ErrorActionPreference = 'Stop'

if ($MinReports -lt 1) {
    throw "MinReports must be >= 1 (got $MinReports)."
}

if (-not (Test-Path $ArtifactsRoot)) {
    throw "Mutation artifacts directory not found: $ArtifactsRoot"
}

$reports = @(Get-ChildItem -Path $ArtifactsRoot -Filter 'mutation-report.json' -Recurse -File)
if ($reports.Count -eq 0) {
    throw "No mutation-report.json files found under $ArtifactsRoot"
}
if ($reports.Count -lt $MinReports) {
    throw "Expected at least $MinReports mutation-report.json files under $ArtifactsRoot, found $($reports.Count) (partial mutation run rejected)."
}

$totalDetected = 0
$totalKilled = 0
$totalTimeout = 0
$totalValid = 0
$dbDetected = 0
$dbKilled = 0
$dbTimeout = 0
$dbValid = 0
$mutatedFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$dbFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($rf in $reports) {
    $json = Get-Content -Path $rf.FullName -Encoding UTF8 -Raw | ConvertFrom-Json
    if (-not $json.files) { continue }
    foreach ($prop in $json.files.PSObject.Properties) {
        $fileName = [System.IO.Path]::GetFileName([string]$prop.Name)
        $det = 0
        $kill = 0
        $to = 0
        $val = 0
        foreach ($m in @($prop.Value.mutants)) {
            if (-not $m) { continue }
            $st = [string]$m.status
            if ($st -eq 'Killed') {
                $kill++
                $det++
                $val++
            }
            elseif ($st -eq 'Timeout') {
                $to++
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
        $totalKilled += $kill
        $totalTimeout += $to
        $totalValid += $val
        if ($fileName -eq 'PlaylistDatabase.cs' -or $fileName -like 'PlaylistDatabase.*.cs') {
            [void]$dbFiles.Add($fileName)
            $dbDetected += $det
            $dbKilled += $kill
            $dbTimeout += $to
            $dbValid += $val
        }
    }
}

if ($totalValid -eq 0) {
    throw "No valid mutants found across mutation reports under $ArtifactsRoot"
}

$inv = [System.Globalization.CultureInfo]::InvariantCulture
$overallDetPct = ($totalDetected * 100.0) / $totalValid
$overallKillPct = ($totalKilled * 100.0) / $totalValid
$dbPart = if ($dbValid -gt 0) {
    $dbDetPct = ($dbDetected * 100.0) / $dbValid
    $dbKillPct = ($dbKilled * 100.0) / $dbValid
    $dbLabel = if ($dbFiles.Count -gt 1) { 'PlaylistDatabase*.cs' } else { 'PlaylistDatabase.cs' }
    [string]::Format($inv, '; `{0}` {1:F2}% killed ({2}/{3}, {4} timeouts; {5:F2}% detected, {6}/{3})', $dbLabel, $dbKillPct, $dbKilled, $dbValid, $dbTimeout, $dbDetPct, $dbDetected)
} else { '' }
$urlPart = if (-not [string]::IsNullOrWhiteSpace($RunUrl)) { " ($RunUrl)" } else { '' }

Write-Output ([string]::Format($inv,
    'Mutation testing (report-only, {0} files): {1:F2}% killed ({2}/{3}, {4} timeouts; {5:F2}% detected, {6}/{3}{7}){8}',
    $mutatedFiles.Count, $overallKillPct, $totalKilled, $totalValid, $totalTimeout, $overallDetPct, $totalDetected, $dbPart, $urlPart))
