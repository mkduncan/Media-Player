<#
.SYNOPSIS
    Filters completed, successful mutation.yml workflow runs down to published
    released commit SHAs only (excluding unreleased main commits and the
    current candidate commit) so run-to-run variation baselines cannot be
    widened by an unreleased regression.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$RunsJsonPath,

    [Parameter(Mandatory = $true)]
    [string]$ReleasedShasCsv,

    [int64]$BeforeRunId = [int64]::MaxValue,

    [string]$ExcludeCommitSha = '',

    [int]$Limit = 3,

    [string]$OutJsonPath = ''
)

$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding ($false)
$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)

if ($Limit -lt 0) {
    throw "Limit must be non-negative (got $Limit)."
}
if (-not (Test-Path -LiteralPath $RunsJsonPath)) {
    throw "RunsJsonPath not found: '$RunsJsonPath'."
}

$releasedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($token in ($ReleasedShasCsv -split '[,;\s]+')) {
    $trimmed = $token.Trim()
    if (-not [string]::IsNullOrWhiteSpace($trimmed)) {
        [void]$releasedSet.Add($trimmed)
    }
}

$raw = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $RunsJsonPath).Path, $utf8Strict)
$parsed = $raw | ConvertFrom-Json
$allRuns = New-Object System.Collections.Generic.List[object]
if ($null -ne $parsed -and ($parsed.PSObject.Properties.Name -contains 'workflow_runs')) {
    foreach ($item in $parsed.workflow_runs) {
        if ($null -ne $item) { $allRuns.Add($item) }
    }
}
elseif ($parsed -is [System.Array]) {
    foreach ($item in $parsed) {
        if ($null -ne $item) { $allRuns.Add($item) }
    }
}
elseif ($null -ne $parsed) {
    $allRuns.Add($parsed)
}

$excludeTrim = if ($null -ne $ExcludeCommitSha) { $ExcludeCommitSha.Trim() } else { '' }
$eligible = New-Object System.Collections.Generic.List[object]
foreach ($run in $allRuns) {
    $wfPath = [string]$run.path
    if (-not $wfPath.Equals('.github/workflows/mutation.yml', [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    if (-not ([string]$run.status).Equals('completed', [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    if (-not ([string]$run.conclusion).Equals('success', [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    $runId = [int64]$run.id
    if ($runId -ge $BeforeRunId) {
        continue
    }
    $headSha = ([string]$run.head_sha).Trim()
    if ([string]::IsNullOrWhiteSpace($headSha)) {
        continue
    }
    if (-not [string]::IsNullOrWhiteSpace($excludeTrim) -and $headSha.Equals($excludeTrim, [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    if (-not $releasedSet.Contains($headSha)) {
        continue
    }
    $eligible.Add($run)
}

$selected = @($eligible | Sort-Object -Property @{ Expression = { [int64]$_.id }; Descending = $true } | Select-Object -First $Limit)
$jsonText = if ($selected.Count -eq 0) {
    '[]'
}
elseif ($selected.Count -eq 1) {
    '[' + (($selected[0] | ConvertTo-Json -Depth 6) -replace "`r?`n", "`n") + ']'
}
else {
    ($selected | ConvertTo-Json -Depth 6) -replace "`r?`n", "`n"
}

if (-not [string]::IsNullOrWhiteSpace($OutJsonPath)) {
    $outDir = Split-Path -Parent $OutJsonPath
    if (-not [string]::IsNullOrWhiteSpace($outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }
    [System.IO.File]::WriteAllText($OutJsonPath, ($jsonText.TrimEnd() + "`n"), $utf8NoBom)
    Write-Host "RELEASED_MUTATION_RUNS_SELECTED=$($selected.Count) released_shas=$($releasedSet.Count)"
}
else {
    Write-Output $jsonText
}
