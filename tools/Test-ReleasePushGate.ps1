<#
.SYNOPSIS
    Verifies that every GitHub Actions workflow configured for `push` on `branches` (excluding
    release.yml) has a completed, successful `push` run on the target commit SHA, and that no
    other `push` workflow run on that commit (excluding release.yml) is pending or unsuccessful.
    Outputs the successful CI push run URL and ID on stdout via `MAIN_CI_RUN_URL=<url>` and `MAIN_CI_RUN_ID=<id>`.
    When -AllowPullRequestEvents is specified (dry-run workflow_dispatch only), accepts completed successful
    `pull_request` runs alongside `push` runs for non-main PR head verification.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Repository,

    [Parameter(Mandatory = $true)]
    [string]$CommitSha,

    [string]$WorkflowsDirectory = '.github/workflows',

    [string]$SelfWorkflowPath = '.github/workflows/release.yml',

    [switch]$AllowPullRequestEvents
)

$ErrorActionPreference = 'Stop'

$sha = $CommitSha.Trim()
if ($sha -notmatch '^[0-9a-fA-F]{7,40}$') {
    throw "Invalid commit SHA '$CommitSha': expected 7 to 40 hexadecimal characters."
}

if ($sha.Length -lt 40) {
    $commitJson = gh api "repos/$Repository/commits/$sha"
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to resolve commit SHA '$sha' in $Repository (gh api exited with $LASTEXITCODE)."
    }
    $commitObj = $commitJson | ConvertFrom-Json
    $sha = [string]$commitObj.sha
    if ($sha -notmatch '^[0-9a-fA-F]{40}$') {
        throw "Resolved commit SHA '$sha' is not a 40-character hexadecimal hash."
    }
}
Write-Host "Checking push workflow gate for $Repository @ $sha"

if (-not (Test-Path $WorkflowsDirectory)) {
    throw "Workflows directory not found: $WorkflowsDirectory"
}

$requiredPaths = New-Object System.Collections.Generic.List[string]
foreach ($wfFile in (Get-ChildItem -Path $WorkflowsDirectory -File | Where-Object { $_.Extension -in @('.yml', '.yaml') } | Sort-Object Name)) {
    $relPath = (".github/workflows/" + $wfFile.Name)
    if ($relPath -ieq $SelfWorkflowPath) { continue }
    $lines = Get-Content -Path $wfFile.FullName -Encoding UTF8
    $inOn = $false
    $onIndent = -1
    $inPush = $false
    $pushIndent = -1
    $hasPushBranches = $false
    foreach ($line in $lines) {
        if ($line -match '^\s*(#|$)') { continue }
        $indent = ($line -replace '^(\s*).*', '$1').Length
        if (-not $inOn) {
            if ($line -match '^\s*["'']?on["'']?\s*:') {
                $inOn = $true
                $onIndent = $indent
            }
            continue
        }
        if ($indent -le $onIndent) {
            break
        }
        if (-not $inPush) {
            if ($line -match '^\s*push\s*:') {
                $inPush = $true
                $pushIndent = $indent
            }
            continue
        }
        if ($indent -le $pushIndent) {
            $inPush = $false
            if ($line -match '^\s*push\s*:') {
                $inPush = $true
                $pushIndent = $indent
            }
            continue
        }
        if ($line -match '^\s*branches\s*:') {
            $hasPushBranches = $true
            break
        }
    }
    if ($hasPushBranches) {
        $requiredPaths.Add($relPath)
    }
}

foreach ($must in @('.github/workflows/ci.yml', '.github/workflows/codeql.yml')) {
    if ($requiredPaths -notcontains $must) {
        throw "Expected required push workflow '$must' was not discovered under $WorkflowsDirectory (found: $($requiredPaths -join ', '))."
    }
}
Write-Host "Required push-branch workflows ($($requiredPaths.Count)): $($requiredPaths -join ', ')"

# Paginate through workflow runs for $sha without relying on `--jq` quoting quirks.
$allRuns = New-Object System.Collections.Generic.List[object]
$page = 1
while ($true) {
    $eventQuery = if ($AllowPullRequestEvents) { '' } else { '&event=push' }
    $raw = gh api "repos/$Repository/actions/runs?head_sha=$sha${eventQuery}&per_page=100&page=$page"
    if ($LASTEXITCODE -ne 0) {
        throw "gh api actions/runs failed for $sha (page $page, exit $LASTEXITCODE)."
    }
    $parsed = $raw | ConvertFrom-Json
    $batch = @($parsed.workflow_runs)
    foreach ($item in $batch) {
        if ($item) { $allRuns.Add($item) }
    }
    if ($batch.Count -lt 100 -or $allRuns.Count -ge [int]$parsed.total_count) {
        break
    }
    $page++
}

$pushRuns = if ($AllowPullRequestEvents) {
    @($allRuns | Where-Object { ([string]$_.path) -ine $SelfWorkflowPath -and ([string]$_.event -in @('push', 'pull_request')) })
} else {
    @($allRuns | Where-Object { ([string]$_.path) -ine $SelfWorkflowPath })
}
$eventLabel = if ($AllowPullRequestEvents) { 'push/pull_request' } else { 'push' }
Write-Host "Found $($pushRuns.Count) $eventLabel workflow run(s) on $sha (excluding $SelfWorkflowPath)."

$byPath = @{}
foreach ($r in $pushRuns) {
    $p = [string]$r.path
    if (-not $byPath.ContainsKey($p)) {
        $byPath[$p] = New-Object System.Collections.Generic.List[object]
    }
    $byPath[$p].Add($r)
}

$allPathsToCheck = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($p in $requiredPaths) { [void]$allPathsToCheck.Add($p) }
foreach ($p in $byPath.Keys) { [void]$allPathsToCheck.Add($p) }

$failures = New-Object System.Collections.Generic.List[string]
$ciRunUrl = ''
$ciRunId = ''

foreach ($wfPath in ($allPathsToCheck | Sort-Object)) {
    if (-not $byPath.ContainsKey($wfPath) -or $byPath[$wfPath].Count -eq 0) {
        $failures.Add("$wfPath : no $eventLabel workflow run found on $sha")
        continue
    }
    $runsForWf = @($byPath[$wfPath] | Sort-Object -Property @{ Expression = { [int64]$_.id }; Descending = $true })
    $active = @($runsForWf | Where-Object { $_.status -ne 'completed' })
    if ($active.Count -gt 0) {
        $activeIds = ($active | ForEach-Object { "$($_.id)($($_.status))" }) -join ', '
        $failures.Add("$wfPath : $eventLabel workflow run(s) still active on $sha ($activeIds)")
        continue
    }
    $latest = $runsForWf[0]
    if ([string]$latest.conclusion -ne 'success') {
        $failures.Add("$wfPath : latest $eventLabel run $($latest.id) concluded '$($latest.conclusion)' (expected 'success') - $($latest.html_url)")
        continue
    }
    Write-Host "  OK  $wfPath -> run $($latest.id) ($($latest.event), success) $($latest.html_url)"
    if ($wfPath -ieq '.github/workflows/ci.yml') {
        $ciRunUrl = [string]$latest.html_url
        $ciRunId = [string]$latest.id
    }
}

if ($failures.Count -gt 0) {
    throw ("Release push gate FAILED for ${sha}:`n - " + ($failures -join "`n - "))
}

if ([string]::IsNullOrWhiteSpace($ciRunUrl) -or [string]::IsNullOrWhiteSpace($ciRunId)) {
    throw "Release push gate could not determine the CI run URL/ID for $sha."
}

Write-Host "RELEASE_PUSH_GATE_PASSED=True sha=$sha"
Write-Output "MAIN_CI_RUN_URL=$ciRunUrl"
Write-Output "MAIN_CI_RUN_ID=$ciRunId"
