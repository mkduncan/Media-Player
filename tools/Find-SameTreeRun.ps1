<#
.SYNOPSIS
    Finds a completed, successful GitHub Actions workflow run for the given workflow path whose
    commit tree SHA equals -TreeSha and where every job in -RequiredJobs completed with conclusion
    'success' (explicitly rejecting skipped, failed, cancelled, or missing jobs).
    Prints SAME_TREE_RUN_FOUND=True plus run ID/URL/head SHA on match, or SAME_TREE_RUN_FOUND=False.
#>
[CmdletBinding()]
param(
    [string]$Repository = '',

    [Parameter(Mandatory = $true)]
    [string]$WorkflowPath,

    [Parameter(Mandatory = $true)]
    [string]$TreeSha,

    [Parameter(Mandatory = $true)]
    [string[]]$RequiredJobs,

    [string]$ExcludeRunId = '',

    [int]$MaxRuns = 30,

    [string]$RunsJsonPath = '',

    [string]$CommitTreesJsonPath = '',

    [string]$JobsJsonMapPath = ''
)

$ErrorActionPreference = 'Stop'

$normalizedTree = $TreeSha.Trim().ToLowerInvariant()
if ($normalizedTree -notmatch '^[0-9a-f]{40}$') {
    throw "Invalid TreeSha '$TreeSha': expected a 40-character hexadecimal git tree SHA."
}

$requiredNormalized = @($RequiredJobs | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() })
if ($requiredNormalized.Count -eq 0) {
    throw "At least one job name must be provided in -RequiredJobs."
}

$utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
$offlineMode = -not [string]::IsNullOrWhiteSpace($RunsJsonPath)
if (-not $offlineMode -and [string]::IsNullOrWhiteSpace($Repository)) {
    throw "Either -Repository or -RunsJsonPath must be specified."
}

$runs = New-Object System.Collections.Generic.List[object]
$treeMap = @{}
$jobsMap = @{}

if ($offlineMode) {
    $parsedRuns = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $RunsJsonPath).Path, $utf8Strict) | ConvertFrom-Json
    $runList = if ($parsedRuns.PSObject.Properties.Name -contains 'workflow_runs') { @($parsedRuns.workflow_runs) } else { @($parsedRuns) }
    foreach ($r in $runList) {
        if ($r) { $runs.Add($r) }
    }
    if (-not [string]::IsNullOrWhiteSpace($CommitTreesJsonPath)) {
        $parsedTrees = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $CommitTreesJsonPath).Path, $utf8Strict) | ConvertFrom-Json
        foreach ($prop in $parsedTrees.PSObject.Properties) {
            $treeMap[[string]$prop.Name.ToLowerInvariant()] = ([string]$prop.Value).Trim().ToLowerInvariant()
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($JobsJsonMapPath)) {
        $parsedJobs = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $JobsJsonMapPath).Path, $utf8Strict) | ConvertFrom-Json
        foreach ($prop in $parsedJobs.PSObject.Properties) {
            $jobsMap[[string]$prop.Name] = @($prop.Value)
        }
    }
}
else {
    $wfFile = [System.IO.Path]::GetFileName($WorkflowPath)
    $rawRuns = & gh api "repos/$Repository/actions/workflows/$wfFile/runs?status=success&per_page=$MaxRuns" 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "gh api failed listing runs for '$wfFile' in '$Repository': $rawRuns"
    }
    $parsedRuns = (($rawRuns | Out-String) | ConvertFrom-Json)
    foreach ($r in @($parsedRuns.workflow_runs)) {
        if ($r) { $runs.Add($r) }
    }
}

$candidates = @(
    $runs |
        Where-Object {
            ([string]$_.status -eq 'completed') -and
            ([string]$_.conclusion -eq 'success') -and
            ([string]$_.id -ne $ExcludeRunId.Trim()) -and
            ([string]::IsNullOrWhiteSpace([string]$_.path) -or [string]$_.path -ieq $WorkflowPath)
        } |
        Sort-Object -Property @{ Expression = { [int64]$_.id }; Descending = $true }
)

foreach ($cand in $candidates) {
    $candId = [string]$cand.id
    $candSha = ([string]$cand.head_sha).Trim().ToLowerInvariant()
    if ($candSha -notmatch '^[0-9a-f]{40}$') { continue }

    $candTree = ''
    if ($treeMap.ContainsKey($candSha)) {
        $candTree = $treeMap[$candSha]
    }
    elseif (-not $offlineMode) {
        $rawTree = & gh api "repos/$Repository/git/commits/$candSha" --jq '.tree.sha' 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($rawTree)) {
            $candTree = ($rawTree | Out-String).Trim().ToLowerInvariant()
            $treeMap[$candSha] = $candTree
        }
    }
    if ($candTree -ne $normalizedTree) { continue }

    $candJobs = @()
    if ($jobsMap.ContainsKey($candId)) {
        $candJobs = @($jobsMap[$candId])
    }
    elseif (-not $offlineMode) {
        $rawJobs = & gh api "repos/$Repository/actions/runs/$candId/jobs?per_page=100" 2>$null
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($rawJobs)) { continue }
        $parsedJobObj = (($rawJobs | Out-String) | ConvertFrom-Json)
        $candJobs = @($parsedJobObj.jobs)
    }

    $allRequiredPassed = $true
    foreach ($reqName in $requiredNormalized) {
        $job = $candJobs | Where-Object { [string]$_.name -eq $reqName } | Select-Object -First 1
        if (-not $job -or [string]$job.status -ne 'completed' -or [string]$job.conclusion -ne 'success') {
            $allRequiredPassed = $false
            break
        }
    }
    if (-not $allRequiredPassed) { continue }

    Write-Output "SAME_TREE_RUN_FOUND=True"
    Write-Output "SAME_TREE_RUN_ID=$candId"
    Write-Output "SAME_TREE_RUN_URL=$([string]$cand.html_url)"
    Write-Output "SAME_TREE_HEAD_SHA=$candSha"
    exit 0
}

Write-Output "SAME_TREE_RUN_FOUND=False"
exit 0
