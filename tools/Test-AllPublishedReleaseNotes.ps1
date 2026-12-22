<#
.SYNOPSIS
    Runs Test-ReleaseNotesText.ps1 over every published (non-draft) GitHub release body
    and fails if fewer than MinExpectedCount releases are found or if any release body fails.
#>
[CmdletBinding()]
param(
    [string]$Repository = '',

    [string]$ReleasesJsonPath = '',

    [int]$MinExpectedCount = 1,

    [string]$RequireTag = ''
)

$ErrorActionPreference = 'Stop'

if ($MinExpectedCount -lt 1) {
    throw "MinExpectedCount must be at least 1 (got $MinExpectedCount)."
}

$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$validatorPath = Join-Path $scriptDir 'Test-ReleaseNotesText.ps1'
if (-not (Test-Path -LiteralPath $validatorPath -PathType Leaf)) {
    throw "Validator script not found: '$validatorPath'."
}

$utf8NoBom = New-Object System.Text.UTF8Encoding ($false)
$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)

$allReleases = New-Object System.Collections.Generic.List[object]
if (-not [string]::IsNullOrWhiteSpace($ReleasesJsonPath)) {
    if (-not (Test-Path -LiteralPath $ReleasesJsonPath -PathType Leaf)) {
        throw "Releases JSON file not found: '$ReleasesJsonPath'."
    }
    $rawJson = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $ReleasesJsonPath).Path, $utf8Strict)
    $parsed = $rawJson | ConvertFrom-Json
    foreach ($item in @($parsed)) {
        if ($null -ne $item) {
            if ($item -is [System.Array] -or $item -is [System.Collections.IList]) {
                foreach ($nested in $item) {
                    if ($null -ne $nested) { $allReleases.Add($nested) }
                }
            }
            else {
                $allReleases.Add($item)
            }
        }
    }
}
else {
    if ([string]::IsNullOrWhiteSpace($Repository)) {
        throw "Either -Repository or -ReleasesJsonPath is required."
    }
    $rawPages = & gh api "repos/$Repository/releases?per_page=100" --paginate --slurp 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "gh api failed while listing releases for '$Repository': $rawPages"
    }
    $pages = (($rawPages | Out-String) | ConvertFrom-Json)
    foreach ($page in @($pages)) {
        foreach ($rel in @($page)) {
            if ($null -ne $rel) { $allReleases.Add($rel) }
        }
    }
}

$published = @($allReleases | Where-Object { -not $_.draft } | Sort-Object -Property published_at, tag_name)
if ($published.Count -lt $MinExpectedCount) {
    throw "Expected at least $MinExpectedCount published releases, found $($published.Count)."
}
if (-not [string]::IsNullOrWhiteSpace($RequireTag) -and -not ($published | Where-Object { [string]$_.tag_name -eq $RequireTag })) {
    throw "Required published release tag '$RequireTag' was not found among $($published.Count) published release(s)."
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("AllReleaseNotes_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

$failures = New-Object System.Collections.Generic.List[string]
try {
    foreach ($rel in $published) {
        $tag = [string]$rel.tag_name
        $safeTag = [regex]::Replace($tag, '[^A-Za-z0-9._-]', '_')
        if ([string]::IsNullOrWhiteSpace($safeTag)) { $safeTag = 'unnamed' }
        $notePath = Join-Path $tempDir "$safeTag.md"
        $body = if ($null -eq $rel.body) { '' } else { [string]$rel.body }
        [System.IO.File]::WriteAllText($notePath, $body, $utf8NoBom)

        try {
            & $validatorPath -Path $notePath | Out-Null
            Write-Host "  PASS $tag ($($body.Length) chars)"
        }
        catch {
            $detail = ($_.Exception.Message -replace '\r?\n', ' ').Trim()
            Write-Host "  FAIL $tag : $detail"
            $failures.Add("${tag}: $detail")
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($failures.Count -gt 0) {
    throw ("Published release notes validation FAILED for $($failures.Count)/$($published.Count) release(s):`n - " + ($failures -join "`n - "))
}

Write-Host "ALL_PUBLISHED_RELEASE_NOTES_OK=True checked=$($published.Count) failed=0"
