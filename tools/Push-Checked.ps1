<#
.SYNOPSIS
    Runs fast local pre-push checks (git diff --check, Test-DocsParity.ps1, and compilation of the program
    and the two test projects, one at a time, when C# files changed) and pushes only if every check passes.
    Never builds MediaPlayer.sln and never runs a test.
#>
[CmdletBinding()]
param(
    [string]$Remote = 'origin',

    [string]$Ref = '',

    [switch]$SetUpstream,

    [switch]$DryRun,

    [switch]$ForceCompile
)

$ErrorActionPreference = 'Stop'

$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repoRoot = (Resolve-Path -LiteralPath (Split-Path -Parent $scriptDir)).Path

Push-Location -LiteralPath $repoRoot
try {
    $currentBranch = (& git rev-parse --abbrev-ref HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($currentBranch)) {
        throw "Failed to determine current git branch."
    }

    $targetRef = if ([string]::IsNullOrWhiteSpace($Ref)) { $currentBranch } else { $Ref.Trim() }
    if ($targetRef -match '^[+-]' -or $targetRef.Contains(':')) {
        throw "Refusing refspec or prefixed ref '$targetRef'. Pass a plain local branch or tag name that matches HEAD."
    }
    if ($targetRef -eq 'main' -or $targetRef -eq 'refs/heads/main') {
        throw "Refusing to push directly to 'main'. Push a work branch or release tag instead."
    }

    $headSha = (& git rev-parse --verify HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $headSha -notmatch '^[0-9a-fA-F]{40}$') {
        throw "Failed to resolve checked-out HEAD commit."
    }
    $targetSha = (& git rev-parse --verify "${targetRef}^{commit}" 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($targetSha)) {
        throw "Failed to resolve ref '$targetRef' to a local commit."
    }
    $targetSha = $targetSha.Trim()
    if (-not $targetSha.Equals($headSha, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Ref '$targetRef' points to $targetSha, which differs from checked-out HEAD ($headSha). Check out '$targetRef' before pushing."
    }

    if (-not $DryRun) {
        $dirty = @(& git status --porcelain)
        if ($LASTEXITCODE -ne 0) {
            throw "git status --porcelain failed with exit code $LASTEXITCODE."
        }
        if ($dirty.Count -gt 0) {
            throw "Working tree has uncommitted changes; commit or stash them before pushing:`n$($dirty -join "`n")"
        }
    }

    # 1. Whitespace and conflict-marker checks.
    foreach ($diffArgs in @(
        @('diff', '--check'),
        @('diff', '--cached', '--check')
    )) {
        $diffOut = & git @diffArgs 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "git $($diffArgs -join ' ') failed:`n$($diffOut -join "`n")"
        }
    }

    $hasOriginMain = $false
    & git rev-parse --verify -q origin/main 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) {
        $hasOriginMain = $true
        $branchDiffOut = & git diff --check origin/main...HEAD 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "git diff --check origin/main...HEAD failed:`n$($branchDiffOut -join "`n")"
        }
    }

    Write-Host 'CHECK_DIFF_OK=True'

    # 2. Documentation parity and workflow timeout checks.
    $parityScript = Join-Path $repoRoot 'tools' 'Test-DocsParity.ps1'
    $parityOut = & pwsh -NonInteractive -NoProfile -File $parityScript -RepoRoot $repoRoot 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Test-DocsParity.ps1 failed (exit $LASTEXITCODE):`n$($parityOut -join "`n")"
    }
    $paritySummary = $parityOut | Where-Object { $_ -like 'DOCS_PARITY_OK=*' } | Select-Object -Last 1
    Write-Host ($(if ($paritySummary) { $paritySummary } else { 'DOCS_PARITY_OK=True' }))

    # 3. Compile the program and the two test projects, one after another (-m:1), when C# or project files changed.
    $changedFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($hasOriginMain) {
        foreach ($f in @(& git diff --name-only origin/main...HEAD)) {
            if (-not [string]::IsNullOrWhiteSpace($f)) { [void]$changedFiles.Add($f.Trim()) }
        }
    }
    if ($DryRun) {
        foreach ($line in @(& git status --porcelain)) {
            if ($line.Length -ge 4) {
                $p = $line.Substring(3).Trim()
                if ($p -match ' -> (.+)$') { $p = $Matches[1].Trim() }
                if (-not [string]::IsNullOrWhiteSpace($p)) { [void]$changedFiles.Add($p) }
            }
        }
    }

    $needsCompile = [bool]$ForceCompile
    if (-not $needsCompile) {
        foreach ($file in $changedFiles) {
            if ($file -match '\.cs$' -or
                $file -match '^src/MediaPlayer/.*\.(csproj|resx|manifest)$' -or
                $file -match '^tests/[^/]+/[^/]+\.csproj$' -or
                $file -match '^(Directory\.Build\.props|Directory\.Packages\.props)$') {
                $needsCompile = $true
                break
            }
        }
    }

    if ($needsCompile) {
        # Ensure at most one build/test process runs at a time across all sessions.
        $waitDeadline = (Get-Date).AddSeconds(120)
        while ($true) {
            $busy = @(Get-Process -Name cl, clang-cl, dotnet, testhost, ninja -ErrorAction SilentlyContinue)
            if ($busy.Count -eq 0) { break }
            if ((Get-Date) -ge $waitDeadline) {
                $names = ($busy | ForEach-Object { "$($_.ProcessName)($($_.Id))" }) -join ', '
                throw "Timed out waiting for active build/test process(es) to finish: $names"
            }
            Start-Sleep -Seconds 3
        }

        $sdk11Dll = 'C:\Program Files\dotnet\sdk\11.0.101\dotnet.dll'
        $buildPrefix = if (Test-Path -LiteralPath $sdk11Dll -PathType Leaf) { @('exec', $sdk11Dll, 'build') } else { @('build') }

        foreach ($projectPath in @(
            'src/MediaPlayer/MediaPlayer.csproj',
            'tests/MediaPlayer.Tests/MediaPlayer.Tests.csproj',
            'tests/MediaPlayer.Measurements/MediaPlayer.Measurements.csproj'
        )) {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $buildOut = & dotnet @buildPrefix $projectPath '-m:1' '--nologo' '--disable-build-servers' 2>&1
                $buildExit = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $prevEap
            }
            if ($buildExit -ne 0) {
                $tail = @($buildOut | Select-Object -Last 40)
                throw "Compiling $projectPath failed (exit $buildExit):`n$($tail -join "`n")"
            }
            Write-Host "CHECK_COMPILE_OK=True project=$projectPath"
        }
    }
    else {
        Write-Host 'CHECK_COMPILE_SKIPPED=True reason=no-csharp-changes'
    }

    # 4. Push (never force-push).
    $isTag = $false
    & git rev-parse --verify -q "refs/tags/$targetRef" 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) { $isTag = $true }

    $pushArgs = New-Object System.Collections.Generic.List[string]
    $pushArgs.Add('push')
    if (-not $isTag) {
        $hasUpstream = $false
        if ($targetRef -eq $currentBranch) {
            & git rev-parse --abbrev-ref --symbolic-full-name '@{u}' 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { $hasUpstream = $true }
        }
        if ($SetUpstream -or -not $hasUpstream) {
            $pushArgs.Add('-u')
        }
    }
    $pushArgs.Add($Remote)
    $pushArgs.Add($targetRef)

    if ($DryRun) {
        Write-Host "DRY_RUN_PUSH_CMD=git $($pushArgs -join ' ')"
        Write-Output 'PUSH_CHECKED_OK=True dry_run=True'
        exit 0
    }

    $prevEapPush = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $pushOut = & git @($pushArgs.ToArray()) 2>&1
        $pushExit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEapPush
    }
    if ($pushExit -ne 0) {
        throw "git $($pushArgs -join ' ') failed (exit $pushExit):`n$($pushOut -join "`n")"
    }
    $pushOut | ForEach-Object { Write-Host $_ }
    Write-Output "PUSH_CHECKED_OK=True remote=$Remote ref=$targetRef"
}
finally {
    Pop-Location
}
