<#
.SYNOPSIS
    Verifies a release archive's SHA-256 hash against SHA256SUMS.txt.
    Fails loudly if either file is missing, the checksum line is malformed,
    the filename does not match, or the computed SHA-256 digest differs.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ZipPath,

    [Parameter(Mandatory = $true)]
    [string]$ChecksumsPath
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ZipPath) -or -not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
    throw "Release archive not found: '$ZipPath'."
}
if ([string]::IsNullOrWhiteSpace($ChecksumsPath) -or -not (Test-Path -LiteralPath $ChecksumsPath -PathType Leaf)) {
    throw "Checksums file not found: '$ChecksumsPath'."
}

$resolvedZip = (Resolve-Path -LiteralPath $ZipPath).Path
$resolvedSums = (Resolve-Path -LiteralPath $ChecksumsPath).Path
$zipLeaf = Split-Path -Leaf $resolvedZip

$utf8Strict = New-Object System.Text.UTF8Encoding ($false, $true)
try {
    $sumsText = [System.IO.File]::ReadAllText($resolvedSums, $utf8Strict)
}
catch [System.Text.DecoderFallbackException] {
    throw "Checksums file '$resolvedSums' contains invalid UTF-8 bytes: $($_.Exception.Message)"
}

$lines = @($sumsText -split '\r?\n' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
if ($lines.Count -eq 0) {
    throw "Checksums file '$resolvedSums' is empty."
}

$expected = $null
foreach ($line in $lines) {
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
        throw "Malformed checksum entry in '$resolvedSums': '$line'"
    }
    $entryHash = $Matches[1].ToLowerInvariant()
    $entryFile = $Matches[2].Trim()
    if ([string]::Equals($entryFile, $zipLeaf, [System.StringComparison]::Ordinal)) {
        if ($null -ne $expected) {
            throw "Duplicate checksum entry for '$zipLeaf' in '$resolvedSums'."
        }
        $expected = $entryHash
    }
}

if ($null -eq $expected) {
    throw "No checksum entry matching filename '$zipLeaf' found in '$resolvedSums'."
}

$sha256 = [System.Security.Cryptography.SHA256]::Create()
$stream = [System.IO.File]::OpenRead($resolvedZip)
try {
    $hashBytes = $sha256.ComputeHash($stream)
    $actual = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
}
finally {
    $stream.Dispose()
    $sha256.Dispose()
}
if ($actual -cne $expected) {
    throw "SHA-256 checksum mismatch for '$zipLeaf': expected $expected, actual $actual"
}

Write-Host "ZIP_CHECKSUM_VERIFIED=True sha256=$actual file=$zipLeaf"
