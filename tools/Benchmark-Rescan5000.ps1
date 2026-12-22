<#
.SYNOPSIS
    Interleaved 5,000-file unchanged-folder rescan benchmark comparing the new build
    against the published v1.12.0 release zip in the same CI job.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NewExePath,
    [string]$Repository = 'mkduncan/Media-Player',
    [string]$BaselineTag = 'v1.12.0',
    [int]$FileCount = 5000,
    [int]$Rounds = 5,
    [double]$MaxRatio = 0.50,
    [string]$LogFile = ''
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$logLines = New-Object System.Collections.Generic.List[string]
function Write-BenchLog {
    param([string]$Message)
    $line = "$(Get-Date -Format 'HH:mm:ss.fff') $Message"
    $logLines.Add($line)
    Write-Host $line
}

function Get-StatusBarElement {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    if (-not $MainEl) { return $null }
    $sbCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::StatusBar)
    # _statusStrip is a direct child of MainForm; never use TreeScope.Descendants here so UIA never traverses 5,000 ListView items.
    return $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $sbCond)
}

function Get-StatusBarTexts {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $sb = Get-StatusBarElement -MainEl $MainEl
    if (-not $sb) { return @() }
    $txtCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $texts = New-Object System.Collections.Generic.List[string]
    foreach ($ch in $sb.FindAll([System.Windows.Automation.TreeScope]::Children, $txtCond)) {
        try {
            $n = [string]$ch.Current.Name
            if (-not [string]::IsNullOrWhiteSpace($n)) { $texts.Add($n.Trim()) }
        }
        catch { }
    }
    return $texts.ToArray()
}

function Wait-UntilAppReady {
    param(
        [System.Diagnostics.Process]$Proc,
        [string]$ProfileDir,
        [int]$TimeoutSeconds = 60,
        [switch]$RequireReadyStatus
    )
    $logPath = Join-Path (Join-Path $ProfileDir 'Logs') 'app.log'
    $dl = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $mainEl = $null
    $lastLogReady = $false
    $lastHwnd = [IntPtr]::Zero
    $lastStatus = ''
    while ([DateTime]::UtcNow -lt $dl) {
        if ($Proc.HasExited) {
            throw "MediaPlayer.exe exited prematurely with code $($Proc.ExitCode)."
        }
        $logReady = $false
        if (Test-Path -LiteralPath $logPath) {
            $txt = Get-Content -LiteralPath $logPath -Raw -ErrorAction SilentlyContinue
            if ($txt -and $txt.Contains('MainForm ready')) {
                $logReady = $true
            }
        }
        $lastLogReady = $logReady
        $Proc.Refresh()
        $lastHwnd = $Proc.MainWindowHandle
        if ($logReady -and $Proc.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $mainEl = [System.Windows.Automation.AutomationElement]::FromHandle($Proc.MainWindowHandle)
                if (-not $RequireReadyStatus) {
                    return $mainEl
                }
                $sbTexts = Get-StatusBarTexts -MainEl $mainEl
                $lastStatus = $sbTexts -join ' || '
                foreach ($t in $sbTexts) {
                    if ($t.IndexOf('Ready', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        return $mainEl
                    }
                }
            }
            catch { }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for MediaPlayer.exe ready state in $ProfileDir (logReady=$lastLogReady, hwnd=$lastHwnd, status=[$lastStatus])."
}

function Wait-StatusBarRegex {
    param(
        [System.Windows.Automation.AutomationElement]$MainEl,
        [string]$Pattern,
        [int]$TimeoutSeconds = 180,
        [int]$PollMs = 15,
        [string]$Context = ''
    )
    $dl = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $last = ''
    while ([DateTime]::UtcNow -lt $dl) {
        $items = Get-StatusBarTexts -MainEl $MainEl
        $last = $items -join ' || '
        foreach ($it in $items) {
            if ($it -match $Pattern) {
                return $it
            }
        }
        Start-Sleep -Milliseconds $PollMs
    }
    throw "Timed out waiting for status bar matching '$Pattern' ($Context). Last status: [$last]"
}

function Send-WindowClose {
    param(
        [System.Diagnostics.Process]$Proc,
        [System.Windows.Automation.AutomationElement]$MainEl
    )
    $sent = New-Object System.Collections.Generic.List[string]
    if ($MainEl) {
        try {
            $wpObj = $null
            if ($MainEl.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$wpObj)) {
                ([System.Windows.Automation.WindowPattern]$wpObj).Close()
                $sent.Add('WindowPattern.Close')
            }
        }
        catch {
            $sent.Add("WindowPatternError:$($_.Exception.Message)")
        }
    }
    try {
        $Proc.Refresh()
        if (-not $Proc.HasExited -and $Proc.CloseMainWindow()) {
            $sent.Add('CloseMainWindow=True')
        }
        else {
            $sent.Add('CloseMainWindow=False')
        }
    }
    catch {
        $sent.Add("CloseMainWindowError:$($_.Exception.Message)")
    }
    return ($sent -join ';')
}

function Close-AppCleanly {
    param(
        [System.Diagnostics.Process]$Proc,
        [System.Windows.Automation.AutomationElement]$MainEl = $null,
        [string]$ProfileDir = '',
        [string]$Label = ''
    )
    if (-not $Proc -or $Proc.HasExited) { return }
    $closeSent = Send-WindowClose -Proc $Proc -MainEl $MainEl
    if (-not $Proc.WaitForExit(3000)) {
        if (-not $Proc.HasExited) {
            $closeSentRetry = Send-WindowClose -Proc $Proc -MainEl $MainEl
            $closeSent = "$closeSent | retry: $closeSentRetry"
        }
        if (-not $Proc.WaitForExit(17000)) {
            $diagStatus = ''
            if ($MainEl) {
                try { $diagStatus = (Get-StatusBarTexts -MainEl $MainEl) -join ' || ' } catch { }
            }
            $resp = 'unknown'; $hwndStr = '0'; $title = ''
            try {
                $Proc.Refresh()
                $resp = [string]$Proc.Responding
                $hwndStr = [string]$Proc.MainWindowHandle
                $title = [string]$Proc.MainWindowTitle
            }
            catch { }
            Write-BenchLog "[$Label] SHUTDOWN_TIMEOUT responding=$resp hwnd=$hwndStr title='$title' closeSent=[$closeSent] status=[$diagStatus]"
            if (-not [string]::IsNullOrWhiteSpace($ProfileDir)) {
                $logPath = Join-Path (Join-Path $ProfileDir 'Logs') 'app.log'
                if (Test-Path -LiteralPath $logPath) {
                    $tail = Get-Content -LiteralPath $logPath -Tail 25 -ErrorAction SilentlyContinue
                    foreach ($line in $tail) {
                        Write-BenchLog "[$Label] app.log: $line"
                    }
                }
                else {
                    Write-BenchLog "[$Label] app.log missing at $logPath"
                }
            }
            $Proc.Kill()
            throw "[$Label] MediaPlayer.exe did not exit cleanly within 20s (responding=$resp, hwnd=$hwndStr, closeSent=[$closeSent])."
        }
    }
    if ($Proc.ExitCode -ne 0) {
        throw "[$Label] MediaPlayer.exe exited with non-zero code $($Proc.ExitCode)."
    }
}

function Get-PlaylistRowCount {
    param([string]$DbPath)
    $out = (& python -c "import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0]); c.close()" $DbPath).Trim()
    if ($LASTEXITCODE -ne 0 -or $out -notmatch '^\d+$') {
        throw "Failed to read MediaFiles count from $DbPath (output='$out', exit=$LASTEXITCODE)."
    }
    return [int]$out
}

function Get-Median {
    param([double[]]$Values)
    $sorted = [double[]]$Values.Clone()
    [Array]::Sort($sorted)
    $n = $sorted.Length
    if ($n -eq 0) { throw "Cannot compute median of empty array." }
    if (($n % 2) -eq 1) {
        return $sorted[[int][Math]::Floor($n / 2)]
    }
    return ($sorted[($n / 2) - 1] + $sorted[$n / 2]) / 2.0
}

function Invoke-RescanRun {
    param(
        [string]$ExePath,
        [string]$ProfileDir,
        [string]$MediaDir,
        [string]$AddedPattern,
        [int]$ExpectedCount,
        [string]$Label
    )
    $logFile = Join-Path (Join-Path $ProfileDir 'Logs') 'app.log'
    if (Test-Path -LiteralPath $logFile) { Remove-Item -LiteralPath $logFile -Force }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $ProfileDir, 'Process')
    $mainProc = Start-Process -FilePath $ExePath -PassThru
    $secProc = $null
    try {
        $mainEl = Wait-UntilAppReady -Proc $mainProc -ProfileDir $ProfileDir -TimeoutSeconds 60 -RequireReadyStatus
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $secProc = Start-Process -FilePath $ExePath -ArgumentList "`"$MediaDir`"" -PassThru
        $matched = Wait-StatusBarRegex -MainEl $mainEl -Pattern $AddedPattern -TimeoutSeconds 180 -PollMs 15 -Context $Label
        $sw.Stop()
        $elapsedMs = $sw.Elapsed.TotalMilliseconds
        Write-BenchLog ("[$Label] rescan_ms={0:F1} status='{1}'" -f $elapsedMs, $matched)

        if ($secProc -and -not $secProc.HasExited) {
            [void]$secProc.WaitForExit(5000)
        }
        # Allow OnBackgroundWorkCompleted to release _scanGate outside the timed window before closing.
        Start-Sleep -Milliseconds 250
        Close-AppCleanly -Proc $mainProc -MainEl $mainEl -ProfileDir $ProfileDir -Label $Label

        $rows = Get-PlaylistRowCount -DbPath (Join-Path $ProfileDir 'playlist.db')
        if ($rows -ne $ExpectedCount) {
            throw "[$Label] Expected $ExpectedCount rows in playlist.db after rescan, got $rows."
        }
        Write-BenchLog ("[$Label] elapsed_ms={0:F1} status='{1}' rows={2}" -f $elapsedMs, $matched, $rows)
        return $elapsedMs
    }
    finally {
        if ($secProc -and -not $secProc.HasExited) {
            try { $secProc.Kill() } catch { }
        }
        if ($mainProc -and -not $mainProc.HasExited) {
            try { $mainProc.Kill() } catch { }
        }
    }
}

$resolvedNewExe = (Resolve-Path -LiteralPath $NewExePath).Path
$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repoRoot = Split-Path -Parent $scriptDir
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("RescanBench_" + [Guid]::NewGuid().ToString('N'))
$prevDataDir = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', 'Process')

New-Item -ItemType Directory -Force -Path $workRoot | Out-Null
try {
    $dlDir = Join-Path $workRoot 'baseline-dl'
    $baseExtract = Join-Path $workRoot 'baseline-exe'
    $mediaDir = Join-Path $workRoot 'bench-5000'
    $seedProfile = Join-Path $workRoot 'prof-seed'
    $profOld = Join-Path $workRoot 'prof-old'
    $profNew = Join-Path $workRoot 'prof-new'
    New-Item -ItemType Directory -Force -Path $dlDir, $baseExtract, $mediaDir, $seedProfile | Out-Null

    Write-BenchLog "Downloading baseline release $BaselineTag from $Repository"
    $baseZipName = "MediaPlayer-$($BaselineTag.TrimStart('v'))-win-x64.zip"
    & gh release download $BaselineTag --repo $Repository --pattern $baseZipName --pattern 'SHA256SUMS.txt' --dir $dlDir
    if ($LASTEXITCODE -ne 0) {
        throw "gh release download $BaselineTag failed (exit $LASTEXITCODE)."
    }
    $baseZip = Join-Path $dlDir $baseZipName
    $baseSums = Join-Path $dlDir 'SHA256SUMS.txt'
    $checksumScript = Join-Path $repoRoot 'tools\Test-ReleaseZipChecksum.ps1'
    & pwsh -NoProfile -File $checksumScript -ZipPath $baseZip -ChecksumsPath $baseSums
    if ($LASTEXITCODE -ne 0) {
        throw "Baseline $BaselineTag zip checksum verification failed (exit $LASTEXITCODE)."
    }
    Expand-Archive -LiteralPath $baseZip -DestinationPath $baseExtract -Force
    $baseExe = Join-Path $baseExtract 'MediaPlayer.exe'
    if (-not (Test-Path -LiteralPath $baseExe)) {
        throw "Baseline MediaPlayer.exe not found in $baseExtract."
    }

    Write-BenchLog "Generating 1-second 320x240 clip and copying to $FileCount files"
    $clip0 = Join-Path $mediaDir 'clip_0000.mp4'
    & ffmpeg -y -loglevel error -f lavfi -i testsrc=size=320x240:rate=10:duration=1 -c:v libx264 -pix_fmt yuv420p -movflags +faststart $clip0
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $clip0)) {
        throw "Failed to generate benchmark clip via ffmpeg (exit $LASTEXITCODE)."
    }
    $clipBytes = [System.IO.File]::ReadAllBytes($clip0)
    for ($i = 1; $i -lt $FileCount; $i++) {
        $name = "clip_{0:D4}.mp4" -f $i
        [System.IO.File]::WriteAllBytes((Join-Path $mediaDir $name), $clipBytes)
    }

    # Seed settings.json with PlayOnAdd = false so scans never launch playback.
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $settingsJson = '{"SettingsVersion":"11","PlayOnAdd":false,"ResumePlayback":false}'
    [System.IO.File]::WriteAllText((Join-Path $seedProfile 'settings.json'), $settingsJson, $utf8NoBom)

    Write-BenchLog "Probing clip_0000.mp4 once with $BaselineTag to capture real MediaCache schema row"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $seedProfile, 'Process')
    $seedProc = Start-Process -FilePath $baseExe -ArgumentList "`"$clip0`"" -PassThru
    try {
        $seedEl = Wait-UntilAppReady -Proc $seedProc -ProfileDir $seedProfile -TimeoutSeconds 60
        $seedCacheDir = Join-Path $seedProfile 'DiskCache'
        $seeded = $false
        $seedDl = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $seedDl) {
            if (Test-Path -LiteralPath $seedCacheDir) {
                $dbFile = Get-ChildItem -LiteralPath $seedCacheDir -Filter '*_cache.db' -File -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($dbFile) {
                    $cnt = (& python -c "import sqlite3, sys, urllib.request; uri = 'file:' + urllib.request.pathname2url(sys.argv[1]) + '?mode=ro'; c = None
try:
    c = sqlite3.connect(uri, uri=True, timeout=0.5)
    print(c.execute('SELECT COUNT(*) FROM MediaCache WHERE IsValid = 1').fetchone()[0])
except sqlite3.Error:
    print(0)
finally:
    if c is not None: c.close()" $dbFile.FullName)
                    if ($LASTEXITCODE -eq 0 -and $cnt -and ([int]$cnt.Trim()) -ge 1) {
                        $seeded = $true
                        break
                    }
                }
            }
            Start-Sleep -Milliseconds 200
        }
        if (-not $seeded) {
            throw "Baseline $BaselineTag did not cache clip_0000.mp4 within 30s."
        }
        Close-AppCleanly -Proc $seedProc -MainEl $seedEl -ProfileDir $seedProfile -Label "seed-$BaselineTag"
    }
    finally {
        if ($seedProc -and -not $seedProc.HasExited) {
            try { $seedProc.Kill() } catch { }
        }
    }

    Write-BenchLog "Cloning probed MediaCache row for remaining $($FileCount - 1) files with real on-disk timestamps"
    $clonePy = @'
import datetime, glob, hashlib, os, sqlite3, sys

media_dir, cache_dir, file_count = sys.argv[1], sys.argv[2], int(sys.argv[3])
dbs = glob.glob(os.path.join(cache_dir, "*_cache.db"))
if len(dbs) != 1:
    raise SystemExit(f"Expected exactly 1 cache db in {cache_dir}, found {dbs}")
db_path = dbs[0]

def fmt_utc(ns):
    sec, rem_ns = divmod(ns, 1_000_000_000)
    dt = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc) + datetime.timedelta(seconds=sec, microseconds=rem_ns // 1000)
    frac7 = (rem_ns // 100) % 10_000_000
    return dt.strftime("%Y-%m-%dT%H:%M:%S.") + f"{frac7:07d}Z"

con = sqlite3.connect(db_path)
try:
    con.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    cols = [r[1] for r in con.execute("PRAGMA table_info(MediaCache);").fetchall()]
    row = con.execute(f"SELECT {', '.join(cols)} FROM MediaCache LIMIT 1;").fetchone()
    if row is None:
        raise SystemExit("MediaCache has no seed row")
    idx = {name: i for i, name in enumerate(cols)}
    now_iso = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z")
    placeholders = ", ".join("?" for _ in cols)
    sql = f"INSERT OR REPLACE INTO MediaCache ({', '.join(cols)}) VALUES ({placeholders});"
    batch = []
    for i in range(file_count):
        name = f"clip_{i:04d}.mp4"
        fp = os.path.join(media_dir, name)
        st = os.stat(fp)
        mtime_iso = fmt_utc(st.st_mtime_ns)
        vals = list(row)
        vals[idx["FilePath"]] = fp
        vals[idx["Filename"]] = name
        vals[idx["Directory"]] = media_dir
        vals[idx["FileSize"]] = st.st_size
        vals[idx["LastModified"]] = mtime_iso
        vals[idx["LastAccessed"]] = mtime_iso
        vals[idx["CreationDate"]] = mtime_iso
        if "LastScanned" in idx:
            vals[idx["LastScanned"]] = now_iso
        if "FileHash" in idx:
            dotnet_ticks = (st.st_mtime_ns // 100) + 621355968000000000
            vals[idx["FileHash"]] = hashlib.sha256(f"{fp}|{st.st_size}|{dotnet_ticks}".encode("utf-8")).hexdigest().upper()
        batch.append(tuple(vals))
    con.execute("DELETE FROM MediaCache;")
    con.execute("DELETE FROM DirectoryCache;")
    con.executemany(sql, batch)
    con.commit()
    con.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    count = con.execute("SELECT COUNT(*) FROM MediaCache WHERE IsValid = 1;").fetchone()[0]
    print(count)
finally:
    con.close()
'@
    $clonedCount = ($clonePy | & python - $mediaDir (Join-Path $seedProfile 'DiskCache') $FileCount).Trim()
    if ($LASTEXITCODE -ne 0 -or ([int]$clonedCount) -ne $FileCount) {
        throw "Failed to clone MediaCache rows (got '$clonedCount', exit=$LASTEXITCODE)."
    }

    # Remove playlist.db from seed so each binary populates its own DirectoryCache and playlist.db during warm-up.
    $seedPlaylistDb = Join-Path $seedProfile 'playlist.db'
    foreach ($f in @($seedPlaylistDb, "$seedPlaylistDb-wal", "$seedPlaylistDb-shm", "$seedPlaylistDb-journal")) {
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force }
    }
    Copy-Item -LiteralPath $seedProfile -Destination $profOld -Recurse -Force
    Copy-Item -LiteralPath $seedProfile -Destination $profNew -Recurse -Force

    $numPattern = $FileCount.ToString('N0', [System.Globalization.CultureInfo]::InvariantCulture)
    $rawPattern = [string]$FileCount
    $addedPattern = "Added\s+($([regex]::Escape($numPattern))|$rawPattern)\s+files"

    Write-BenchLog "Warm-up rescan for $BaselineTag and new build"
    [void](Invoke-RescanRun -ExePath $baseExe -ProfileDir $profOld -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "warmup-$BaselineTag")
    [void](Invoke-RescanRun -ExePath $resolvedNewExe -ProfileDir $profNew -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "warmup-new")

    $oldTimes = New-Object System.Collections.Generic.List[double]
    $newTimes = New-Object System.Collections.Generic.List[double]
    for ($r = 1; $r -le $Rounds; $r++) {
        if (($r % 2) -eq 1) {
            $tOld = Invoke-RescanRun -ExePath $baseExe -ProfileDir $profOld -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "r$r-$BaselineTag"
            $tNew = Invoke-RescanRun -ExePath $resolvedNewExe -ProfileDir $profNew -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "r$r-new"
        }
        else {
            $tNew = Invoke-RescanRun -ExePath $resolvedNewExe -ProfileDir $profNew -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "r$r-new"
            $tOld = Invoke-RescanRun -ExePath $baseExe -ProfileDir $profOld -MediaDir $mediaDir -AddedPattern $addedPattern -ExpectedCount $FileCount -Label "r$r-$BaselineTag"
        }
        $oldTimes.Add($tOld)
        $newTimes.Add($tNew)
    }

    $medOld = Get-Median -Values ($oldTimes.ToArray())
    $medNew = Get-Median -Values ($newTimes.ToArray())
    if ($medOld -le 0.0) {
        throw "Invalid baseline median time: $medOld ms."
    }
    $ratio = $medNew / $medOld
    $pass = ($ratio -le $MaxRatio)

    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $oldListStr = (($oldTimes.ToArray() | ForEach-Object { $_.ToString('F1', $inv) }) -join ',')
    $newListStr = (($newTimes.ToArray() | ForEach-Object { $_.ToString('F1', $inv) }) -join ',')
    Write-BenchLog "RESCAN_5000_V1120_TIMES_MS=[$oldListStr]"
    Write-BenchLog "RESCAN_5000_NEW_TIMES_MS=[$newListStr]"
    Write-BenchLog ("RESCAN_5000_V1120_MEDIAN_MS={0} RESCAN_5000_NEW_MEDIAN_MS={1} RESCAN_5000_RATIO={2} RESCAN_5000_MAX_RATIO={3} RESCAN_5000_PASS={4}" -f `
        $medOld.ToString('F1', $inv), $medNew.ToString('F1', $inv), $ratio.ToString('F3', $inv), $MaxRatio.ToString('F2', $inv), $pass)

    if (-not $pass) {
        throw ("Rescan benchmark FAILED: ratio {0} exceeded max allowed {1} ({2} ms vs {3} ms)." -f `
            $ratio.ToString('F3', $inv), $MaxRatio.ToString('F2', $inv), $medNew.ToString('F1', $inv), $medOld.ToString('F1', $inv))
    }
}
finally {
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $prevDataDir, 'Process')
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        try {
            $dir = Split-Path -Parent $LogFile
            if (-not [string]::IsNullOrWhiteSpace($dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [System.IO.File]::WriteAllLines($LogFile, $logLines, $utf8NoBom)
        }
        catch { }
    }
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
