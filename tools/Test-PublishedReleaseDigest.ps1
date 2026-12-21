<#
.SYNOPSIS
    Downloads a published GitHub release zip asset after publishing and verifies its
    SHA-256 digest matches both SHA256SUMS.txt and (when present) the GitHub asset API digest.
.DESCRIPTION
    Logs DIGEST_MATCH=True on match and exits 0. Logs DIGEST_MATCH=False and throws
    (non-zero exit) on mismatch, missing asset, or if the release is still a draft.
#>
[CmdletBinding()]
param(
    [string]$Repository = '',

    [string]$TagName = '',

    [Parameter(Mandatory = $true)]
    [string]$ZipName,

    [Parameter(Mandatory = $true)]
    [string]$ChecksumsPath,

    [string]$LocalZipPathForTests = '',

    [string]$ExpectedAssetDigestForTests = ''
)

$ErrorActionPreference = 'Stop'
$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)

if ([string]::IsNullOrWhiteSpace($ChecksumsPath) -or -not (Test-Path -LiteralPath $ChecksumsPath)) {
    throw "Checksums file not found: '$ChecksumsPath'."
}

$checksumLines = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $ChecksumsPath).Path, $utf8Strict) -replace "`r?`n", "`n"
$expectedSha256 = ''
foreach ($rawLine in ($checksumLines -split "`n")) {
    $line = $rawLine.Trim()
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $m = [regex]::Match($line, '^([0-9a-fA-F]{64})\s+\*?(.+)$')
    if ($m.Success -and $m.Groups[2].Value.Trim() -eq $ZipName) {
        $expectedSha256 = $m.Groups[1].Value.ToLowerInvariant()
        break
    }
}
if ([string]::IsNullOrWhiteSpace($expectedSha256)) {
    throw "Could not find a valid SHA-256 entry for '$ZipName' in '$ChecksumsPath'."
}

$tmpDir = ''
$zipFileToHash = ''
$apiDigest = ''
$displayTag = if ([string]::IsNullOrWhiteSpace($TagName)) { 'offline-test' } else { $TagName.Trim() }

try {
    if (-not [string]::IsNullOrWhiteSpace($LocalZipPathForTests)) {
        if (-not (Test-Path -LiteralPath $LocalZipPathForTests)) {
            throw "LocalZipPathForTests not found: '$LocalZipPathForTests'."
        }
        $zipFileToHash = (Resolve-Path -LiteralPath $LocalZipPathForTests).Path
        $apiDigest = if ($null -ne $ExpectedAssetDigestForTests) { $ExpectedAssetDigestForTests.Trim() } else { '' }
    }
    else {
        if ([string]::IsNullOrWhiteSpace($Repository) -or [string]::IsNullOrWhiteSpace($TagName)) {
            throw "Both -Repository and -TagName are required unless -LocalZipPathForTests is provided."
        }
        $release = $null
        $lastErr = ''
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $raw = & gh api "repos/$Repository/releases/tags/$displayTag" 2>&1
                $exitCode = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $prevEap
            }
            if ($exitCode -eq 0) {
                $release = ($raw | Out-String) | ConvertFrom-Json
                break
            }
            $lastErr = ($raw | Out-String).Trim()
            if ($attempt -lt 3) {
                Start-Sleep -Seconds 3
            }
        }
        if ($null -eq $release) {
            throw "Failed to fetch published release '$displayTag' from '$Repository': $lastErr"
        }
        if ($release.draft -eq $true) {
            throw "Refusing post-publish digest check: release '$displayTag' is still a draft."
        }

        $asset = $null
        if ($null -ne $release.assets) {
            foreach ($a in $release.assets) {
                if ($null -ne $a -and [string]$a.name -eq $ZipName) {
                    $asset = $a
                    break
                }
            }
        }
        if ($null -eq $asset) {
            throw "Published release '$displayTag' does not contain asset '$ZipName'."
        }
        if ($null -ne $asset.digest) {
            $apiDigest = ([string]$asset.digest).Trim()
        }

        $tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ('mp_pub_digest_' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $tmpDir | Out-Null
        & gh release download $displayTag --repo $Repository --pattern $ZipName --dir $tmpDir --clobber
        if ($LASTEXITCODE -ne 0) {
            throw "gh release download failed for '$displayTag'/'$ZipName' (exit $LASTEXITCODE)."
        }
        $downloaded = Join-Path $tmpDir $ZipName
        if (-not (Test-Path -LiteralPath $downloaded)) {
            throw "Downloaded release zip not found at '$downloaded'."
        }
        $zipFileToHash = $downloaded
    }

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($zipFileToHash)
    try {
        $hashBytes = $sha256.ComputeHash($stream)
        $actualSha256 = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $stream.Dispose()
        $sha256.Dispose()
    }
    $fileMatch = ($actualSha256 -eq $expectedSha256)
    $apiMatch = $true
    if (-not [string]::IsNullOrWhiteSpace($apiDigest)) {
        $dm = [regex]::Match($apiDigest, '^sha256:([0-9a-fA-F]{64})$')
        if (-not $dm.Success) {
            $apiMatch = $false
        }
        else {
            $apiHex = $dm.Groups[1].Value.ToLowerInvariant()
            $apiMatch = ($apiHex -eq $expectedSha256 -and $apiHex -eq $actualSha256)
        }
    }

    if ($fileMatch -and $apiMatch) {
        Write-Host "DIGEST_MATCH=True tag=$displayTag asset=$ZipName sha256=$actualSha256"
        exit 0
    }

    Write-Host "DIGEST_MATCH=False tag=$displayTag asset=$ZipName expected=$expectedSha256 actual=$actualSha256 api_digest=$apiDigest"
    throw "DIGEST_MATCH=False; post-publish digest mismatch for '$displayTag'/'$ZipName' (expected=$expectedSha256, actual=$actualSha256, api_digest=$apiDigest)."
}
finally {
    if (-not [string]::IsNullOrWhiteSpace($tmpDir) -and (Test-Path -LiteralPath $tmpDir)) {
        Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
