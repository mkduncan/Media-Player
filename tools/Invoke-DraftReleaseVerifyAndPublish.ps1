<#
.SYNOPSIS
    Creates a GitHub draft release, uploads the release archive and SHA256SUMS.txt,
    downloads both assets back from the draft via the GitHub Release Assets API,
    verifies the downloaded zip against both the downloaded and local SHA256SUMS.txt,
    verifies the draft release body is byte-identical to -NotesFile,
    and publishes the release ONLY after verification succeeds. When -DryRun is specified,
    deletes the temporary dry-run draft release in finally (pass or fail) and verifies it is gone.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Repository,

    [Parameter(Mandatory = $true)]
    [string]$TagName,

    [Parameter(Mandatory = $true)]
    [string]$TargetCommitish,

    [Parameter(Mandatory = $true)]
    [string]$Title,

    [Parameter(Mandatory = $true)]
    [string]$NotesFile,

    [Parameter(Mandatory = $true)]
    [string]$ZipPath,

    [Parameter(Mandatory = $true)]
    [string]$ChecksumsPath,

    [switch]$DryRun,

    [switch]$CorruptUpload
)

$ErrorActionPreference = 'Stop'

if ($CorruptUpload -and -not $DryRun) {
    throw "-CorruptUpload is only allowed with -DryRun."
}

if ([string]::IsNullOrWhiteSpace($Repository)) {
    throw "Repository is required."
}
if ([string]::IsNullOrWhiteSpace($TagName)) {
    throw "TagName is required."
}
if ([string]::IsNullOrWhiteSpace($TargetCommitish)) {
    throw "TargetCommitish is required."
}
if ([string]::IsNullOrWhiteSpace($Title)) {
    throw "Title is required."
}

if ([string]::IsNullOrWhiteSpace($NotesFile) -or -not (Test-Path -LiteralPath $NotesFile -PathType Leaf)) {
    throw "Release notes file not found: '$NotesFile'."
}
if ([string]::IsNullOrWhiteSpace($ZipPath) -or -not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
    throw "Release archive not found: '$ZipPath'."
}
if ([string]::IsNullOrWhiteSpace($ChecksumsPath) -or -not (Test-Path -LiteralPath $ChecksumsPath -PathType Leaf)) {
    throw "Checksums file not found: '$ChecksumsPath'."
}

if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN)) {
    throw "GH_TOKEN environment variable is required."
}

$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$checksumScript = Join-Path $scriptDir 'Test-ReleaseZipChecksum.ps1'
if (-not (Test-Path -LiteralPath $checksumScript -PathType Leaf)) {
    throw "Checksum verifier script not found: '$checksumScript'."
}

$curlExe = (Get-Command curl.exe -ErrorAction SilentlyContinue)
if (-not $curlExe) {
    throw "curl.exe was not found on PATH."
}
$pwshExe = (Get-Command pwsh -ErrorAction SilentlyContinue)
$psExePath = if ($pwshExe) { $pwshExe.Source } else { (Get-Process -Id $PID).Path }

$resolvedNotes = (Resolve-Path -LiteralPath $NotesFile).Path
$resolvedZip = (Resolve-Path -LiteralPath $ZipPath).Path
$resolvedSums = (Resolve-Path -LiteralPath $ChecksumsPath).Path
$zipLeaf = Split-Path -Leaf $resolvedZip
$sumsLeaf = Split-Path -Leaf $resolvedSums

$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)
$utf8NoBom = New-Object System.Text.UTF8Encoding ($false)

$releaseId = [int64]0
$publishedSuccessfully = $false
$primaryFailed = $false

try {
    $notesText = [System.IO.File]::ReadAllText($resolvedNotes, $utf8Strict)
}
catch [System.Text.DecoderFallbackException] {
    throw "Release notes file '$resolvedNotes' contains invalid UTF-8 bytes: $($_.Exception.Message)"
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("DraftReleaseVerify_" + [Guid]::NewGuid().ToString('N'))
$dlDir = Join-Path $workDir 'download'
New-Item -ItemType Directory -Force -Path $dlDir | Out-Null

function Invoke-CurlUpload([string]$UploadBase, [string]$AssetName, [string]$FilePath) {
    $uri = "${UploadBase}?name=$([Uri]::EscapeDataString($AssetName))"
    $out = & $curlExe.Source `
        --fail-with-body -sS -X POST `
        -H "Authorization: Bearer $($env:GH_TOKEN)" `
        -H "Accept: application/vnd.github+json" `
        -H "X-GitHub-Api-Version: 2022-11-28" `
        -H "Content-Type: application/octet-stream" `
        --data-binary "@$FilePath" `
        $uri 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to upload draft release asset '$AssetName' (curl exit $LASTEXITCODE): $out"
    }
}

function Invoke-CurlDownloadAsset([int64]$AssetId, [string]$AssetName, [string]$DestinationPath) {
    $uri = "https://api.github.com/repos/$Repository/releases/assets/$AssetId"
    $out = & $curlExe.Source `
        --fail-with-body -sSL `
        -H "Authorization: Bearer $($env:GH_TOKEN)" `
        -H "Accept: application/octet-stream" `
        -H "X-GitHub-Api-Version: 2022-11-28" `
        -o $DestinationPath `
        $uri 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to download draft release asset '$AssetName' (id=$AssetId, curl exit $LASTEXITCODE): $out"
    }
}

$releaseId = [int64]0
$publishedSuccessfully = $false
$primaryFailed = $false

try {
    # 1. Create draft release (never creates a git tag when draft=true).
    $createPayload = @{
        tag_name         = $TagName
        target_commitish = $TargetCommitish
        name             = $Title
        body             = $notesText
        draft            = $true
        prerelease       = $false
    } | ConvertTo-Json -Depth 4
    $createPayloadPath = Join-Path $workDir 'create-draft.json'
    [System.IO.File]::WriteAllText($createPayloadPath, $createPayload, $utf8NoBom)

    $createdRaw = & gh api -X POST "repos/$Repository/releases" --input $createPayloadPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to create draft release for '$TagName' (gh api exit $LASTEXITCODE): $createdRaw"
    }
    $created = ($createdRaw | Out-String) | ConvertFrom-Json
    $releaseId = [int64]$created.id
    if ($releaseId -le 0 -or $created.draft -ne $true) {
        throw "GitHub did not return a valid draft release (id=$releaseId, draft=$($created.draft))."
    }
    $uploadBase = ([string]$created.upload_url) -replace '\{.*$', ''
    if ([string]::IsNullOrWhiteSpace($uploadBase)) {
        throw "Draft release $releaseId did not return an upload_url."
    }
    Write-Host "DRAFT_RELEASE_CREATED=True id=$releaseId tag=$TagName draft=True dry_run=$([bool]$DryRun)"

    # 2. Upload archive (optionally deliberately corrupted in DryRun mode) and clean SHA256SUMS.txt.
    $uploadZipPath = $resolvedZip
    if ($CorruptUpload) {
        $corruptZipPath = Join-Path $workDir $zipLeaf
        [System.IO.File]::Copy($resolvedZip, $corruptZipPath, $true)
        $bytes = [System.IO.File]::ReadAllBytes($corruptZipPath)
        if ($bytes.Length -le 0) {
            throw "Cannot corrupt empty archive '$resolvedZip'."
        }
        $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 0xFF
        [System.IO.File]::WriteAllBytes($corruptZipPath, $bytes)
        $uploadZipPath = $corruptZipPath
        Write-Host "DRY_RUN_CORRUPT_UPLOAD=True flipped_byte_index=$($bytes.Length - 1) file=$zipLeaf"
    }

    Invoke-CurlUpload -UploadBase $uploadBase -AssetName $zipLeaf -FilePath $uploadZipPath
    Invoke-CurlUpload -UploadBase $uploadBase -AssetName $sumsLeaf -FilePath $resolvedSums

    # 3. Query draft release by ID and download both assets back via asset ID.
    $draftRaw = & gh api "repos/$Repository/releases/$releaseId" 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to fetch draft release $releaseId (gh api exit $LASTEXITCODE): $draftRaw"
    }
    $draftRelease = ($draftRaw | Out-String) | ConvertFrom-Json
    if ($draftRelease.draft -ne $true) {
        throw "Release $releaseId is unexpectedly not a draft (draft=$($draftRelease.draft))."
    }
    $draftBody = if ($null -eq $draftRelease.body) { '' } else { [string]$draftRelease.body }
    if (-not [string]::Equals($draftBody, $notesText, [System.StringComparison]::Ordinal)) {
        $diffAt = -1
        $minLen = [Math]::Min($draftBody.Length, $notesText.Length)
        for ($i = 0; $i -lt $minLen; $i++) {
            if ($draftBody[$i] -ne $notesText[$i]) { $diffAt = $i; break }
        }
        throw "Draft release $releaseId body is not byte-identical to '$resolvedNotes' (expected $($notesText.Length) chars, got $($draftBody.Length) chars, first diff index $diffAt)."
    }
    Write-Host "DRAFT_NOTES_BYTE_IDENTICAL=True chars=$($notesText.Length)"

    $zipAsset = $draftRelease.assets | Where-Object { [string]::Equals([string]$_.name, $zipLeaf, [System.StringComparison]::Ordinal) } | Select-Object -First 1
    $sumsAsset = $draftRelease.assets | Where-Object { [string]::Equals([string]$_.name, $sumsLeaf, [System.StringComparison]::Ordinal) } | Select-Object -First 1
    if (-not $zipAsset) {
        throw "Uploaded archive asset '$zipLeaf' not found on draft release $releaseId."
    }
    if (-not $sumsAsset) {
        throw "Uploaded checksum asset '$sumsLeaf' not found on draft release $releaseId."
    }

    $dlZipPath = Join-Path $dlDir $zipLeaf
    $dlSumsPath = Join-Path $dlDir $sumsLeaf
    Invoke-CurlDownloadAsset -AssetId ([int64]$zipAsset.id) -AssetName $zipLeaf -DestinationPath $dlZipPath
    Invoke-CurlDownloadAsset -AssetId ([int64]$sumsAsset.id) -AssetName $sumsLeaf -DestinationPath $dlSumsPath

    # 4. Verify downloaded draft archive against BOTH downloaded and local SHA256SUMS.txt BEFORE publishing.
    $releaseId = [int64]0
$publishedSuccessfully = $false
$primaryFailed = $false

try {
        & $psExePath -NoProfile -File $checksumScript -ZipPath $dlZipPath -ChecksumsPath $dlSumsPath
        if ($LASTEXITCODE -ne 0) {
            throw "Draft zip checksum verification against downloaded '$sumsLeaf' failed (exit $LASTEXITCODE)."
        }
        & $psExePath -NoProfile -File $checksumScript -ZipPath $dlZipPath -ChecksumsPath $resolvedSums
        if ($LASTEXITCODE -ne 0) {
            throw "Draft zip checksum verification against local '$sumsLeaf' failed (exit $LASTEXITCODE)."
        }
    }
    catch {
        $afterFailDraft = 'unknown'
        $releaseId = [int64]0
$publishedSuccessfully = $false
$primaryFailed = $false

try {
            $failRaw = & gh api "repos/$Repository/releases/$releaseId" 2>&1
            if ($LASTEXITCODE -eq 0) {
                $failObj = ($failRaw | Out-String) | ConvertFrom-Json
                $afterFailDraft = [string]$failObj.draft
            }
        }
        catch { }
        Write-Host "DRAFT_VERIFY_FAILED=True id=$releaseId draft=$afterFailDraft published=False"
        throw
    }

    # 5. In DryRun mode, verify draft state then return so finally deletes the draft release.
    if ($DryRun) {
        $afterDryRaw = & gh api "repos/$Repository/releases/$releaseId" 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to re-check draft release $releaseId after dry-run verification: $afterDryRaw"
        }
        $afterDry = ($afterDryRaw | Out-String) | ConvertFrom-Json
        if ($afterDry.draft -ne $true) {
            throw "Dry-run release $releaseId is unexpectedly not a draft (draft=$($afterDry.draft))."
        }
        Write-Host "DRAFT_DRY_RUN_VERIFIED=True id=$releaseId draft=True published=False"
        return
    }

    # 6. Publish release only after the downloaded draft zip matched both checksum files.
    $publishPayloadPath = Join-Path $workDir 'publish-release.json'
    [System.IO.File]::WriteAllText($publishPayloadPath, '{"draft":false}', $utf8NoBom)
    $pubRaw = & gh api -X PATCH "repos/$Repository/releases/$releaseId" --input $publishPayloadPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to publish verified draft release $releaseId (gh api exit $LASTEXITCODE): $pubRaw"
    }
    $published = ($pubRaw | Out-String) | ConvertFrom-Json
    if ($published.draft -ne $false) {
        throw "Release $releaseId remained a draft after PATCH draft=false."
    }
    $publishedSuccessfully = $true
    Write-Host "RELEASE_PUBLISHED=True id=$releaseId tag=$($published.tag_name) draft=False url=$($published.html_url)"
}
catch {
    $primaryFailed = $true
    throw
}
finally {
    if ($DryRun -and $releaseId -gt 0 -and -not $publishedSuccessfully) {
        $deleteError = $null
        try {
            if (-not $TagName.StartsWith('dry-run-', [System.StringComparison]::Ordinal)) {
                throw "Refusing to delete dry-run release $releaseId because tag '$TagName' does not start with 'dry-run-'."
            }
            $chkRaw = & gh api "repos/$Repository/releases/$releaseId" 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to re-check release $releaseId before deleting dry-run draft (exit $LASTEXITCODE): $chkRaw"
            }
            $chkObj = ($chkRaw | Out-String) | ConvertFrom-Json
            if ($chkObj.draft -ne $true) {
                throw "Refusing to delete release $releaseId because draft=$($chkObj.draft)."
            }
            $delRaw = & gh api -X DELETE "repos/$Repository/releases/$releaseId" 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to delete dry-run draft release $releaseId (exit $LASTEXITCODE): $delRaw"
            }
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $null = & gh api "repos/$Repository/releases/$releaseId" 2>&1
                $probeExit = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $prevEap
            }
            if ($probeExit -eq 0) {
                throw "Dry-run draft release $releaseId is still reachable after DELETE."
            }
            Write-Host "DRAFT_DRY_RUN_DELETED=True id=$releaseId tag=$TagName"
        }
        catch {
            $deleteError = $_.Exception.Message
            Write-Host "DRAFT_DRY_RUN_DELETE_FAILED=True id=$releaseId error=$deleteError"
        }
        if ($null -ne $deleteError -and -not $primaryFailed) {
            throw "Dry-run draft release cleanup failed for id=$releaseId`: $deleteError"
        }
    }
    if (Test-Path -LiteralPath $workDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
