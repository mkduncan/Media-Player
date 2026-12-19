<#
.SYNOPSIS
    Verifies that the published v1.9.0 MediaPlayer.exe opens a 1.10.0-exported XSPF playlist
    containing bookmark <extension> elements without error and imports every track into playlist.db.
#>
[CmdletBinding()]
param(
    [string]$Repository = 'mkduncan/Media-Player',
    [string]$Configuration = 'Release',
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $RepoRoot = Split-Path -Parent $scriptDir
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("XspfCompat190_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

try {
    $mediaDir = Join-Path $workDir 'media'
    $v190Dir = Join-Path $workDir 'v190'
    $v190Extract = Join-Path $workDir 'v190-exe'
    $dataDir = Join-Path $workDir 'data'
    New-Item -ItemType Directory -Force -Path $mediaDir, $v190Dir, $v190Extract, $dataDir | Out-Null

    $clip1 = Join-Path $mediaDir 'clip1.mp4'
    $clip2 = Join-Path $mediaDir 'clip2.mp4'
    $xspfPath = Join-Path $workDir 'bookmarks-110.xspf'
    [System.IO.File]::WriteAllBytes($clip1, [byte[]](1..2048 | ForEach-Object { [byte]($_ % 251) }))
    [System.IO.File]::WriteAllBytes($clip2, [byte[]](1..2048 | ForEach-Object { [byte](($_ * 3) % 251) }))

    # Generate the XSPF using the current branch's real PlaylistFiles.Save implementation.
    $prevXspf = $env:MEDIAPLAYER_EXPORT_XSPF_PATH
    $prevClip1 = $env:MEDIAPLAYER_EXPORT_CLIP1
    $prevClip2 = $env:MEDIAPLAYER_EXPORT_CLIP2
    try {
        $env:MEDIAPLAYER_EXPORT_XSPF_PATH = $xspfPath
        $env:MEDIAPLAYER_EXPORT_CLIP1 = $clip1
        $env:MEDIAPLAYER_EXPORT_CLIP2 = $clip2
        $testProj = Join-Path $RepoRoot 'tests\MediaPlayer.Tests\MediaPlayer.Tests.csproj'
        Push-Location ([System.IO.Path]::GetTempPath())
        try {
            & dotnet test $testProj -c $Configuration --no-build --filter 'FullyQualifiedName~ExportXspfWithBookmarks_ForV190CompatTest' -- xunit.maxParallelThreads=1
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to generate 1.10.0 XSPF fixture (exit $LASTEXITCODE)."
            }
        }
        finally {
            Pop-Location
        }
    }
    finally {
        $env:MEDIAPLAYER_EXPORT_XSPF_PATH = $prevXspf
        $env:MEDIAPLAYER_EXPORT_CLIP1 = $prevClip1
        $env:MEDIAPLAYER_EXPORT_CLIP2 = $prevClip2
    }

    if (-not (Test-Path -LiteralPath $xspfPath)) {
        throw "Exported XSPF file was not created at $xspfPath."
    }

    # Download and verify the published v1.9.0 release binary.
    & gh release download 'v1.9.0' --repo $Repository --pattern 'MediaPlayer-1.9.0-win-x64.zip' --pattern 'SHA256SUMS.txt' --dir $v190Dir
    if ($LASTEXITCODE -ne 0) {
        throw "gh release download v1.9.0 failed (exit $LASTEXITCODE)."
    }

    $zipPath = Join-Path $v190Dir 'MediaPlayer-1.9.0-win-x64.zip'
    $sumsPath = Join-Path $v190Dir 'SHA256SUMS.txt'
    $checksumScript = Join-Path $RepoRoot 'tools\Test-ReleaseZipChecksum.ps1'
    & pwsh -NoProfile -File $checksumScript -ZipPath $zipPath -ChecksumsPath $sumsPath
    if ($LASTEXITCODE -ne 0) {
        throw "v1.9.0 release zip checksum verification failed (exit $LASTEXITCODE)."
    }

    Expand-Archive -Path $zipPath -DestinationPath $v190Extract -Force
    $exePath = Join-Path $v190Extract 'MediaPlayer.exe'
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "MediaPlayer.exe not found inside v1.9.0 zip."
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.Arguments = "`"$xspfPath`""
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['MEDIAPLAYER_DATA_DIR'] = $dataDir
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to launch v1.9.0 MediaPlayer.exe."
    }

    try {
        $logPath = Join-Path (Join-Path $dataDir 'Logs') 'app.log'
        $dbPath = Join-Path $dataDir 'playlist.db'
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        $ready = $false
        $trackCount = 0

        while ([DateTime]::UtcNow -lt $deadline) {
            if ($proc.HasExited) {
                throw "v1.9.0 MediaPlayer.exe exited prematurely with code $($proc.ExitCode)."
            }
            if (-not $ready -and (Test-Path -LiteralPath $logPath)) {
                $logText = Get-Content -LiteralPath $logPath -Raw -ErrorAction SilentlyContinue
                if ($logText -and $logText.Contains('MainForm ready')) {
                    $ready = $true
                }
            }
            if ($ready -and (Test-Path -LiteralPath $dbPath)) {
                $countOut = & python -c "import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0]); c.close()" $dbPath 2>$null
                if ($LASTEXITCODE -eq 0 -and $countOut -match '^\d+$') {
                    $trackCount = [int]$countOut.Trim()
                    if ($trackCount -eq 2) { break }
                }
            }
            Start-Sleep -Milliseconds 300
        }

        if (-not $ready) {
            throw "v1.9.0 MediaPlayer.exe did not log 'MainForm ready' within 30s."
        }
        if ($trackCount -ne 2) {
            $tail = if (Test-Path -LiteralPath $logPath) { (Get-Content -LiteralPath $logPath -Tail 40) -join "`n" } else { '<no log>' }
            throw "Expected v1.9.0 to import 2 tracks from 1.10.0 XSPF, got $trackCount.`n$tail"
        }

        # Give the UI a moment to settle, then close cleanly.
        Start-Sleep -Milliseconds 500
        [void]$proc.CloseMainWindow()
        if (-not $proc.WaitForExit(10000)) {
            $proc.Kill()
            throw "v1.9.0 MediaPlayer.exe did not exit cleanly within 10s."
        }
        if ($proc.ExitCode -ne 0) {
            throw "v1.9.0 MediaPlayer.exe exited with code $($proc.ExitCode)."
        }

        $finalLog = Get-Content -LiteralPath $logPath -Raw
        $errorMatches = [regex]::Matches($finalLog, '(?im)(Load playlist failed|Import failed|XmlException|Couldn''t open|\[Error\])')
        if ($errorMatches.Count -gt 0) {
            $details = ($errorMatches | ForEach-Object { $_.Value }) -join ', '
            throw "v1.9.0 logged error(s) while importing 1.10.0 XSPF: $details"
        }

        Write-Host "V190_XSPF_COMPAT_OK=True tracks=$trackCount exit=$($proc.ExitCode)"
    }
    finally {
        if ($proc -and -not $proc.HasExited) {
            try { $proc.Kill() } catch {}
        }
    }
}
finally {
    if (Test-Path -LiteralPath $workDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
