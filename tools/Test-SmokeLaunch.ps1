<#
.SYNOPSIS
    Runs a clean-profile smoke launch against a built self-contained win-x64 MediaPlayer.exe
    without requiring a .NET SDK or building tests (suitable for Windows 11 ARM64 x64 emulation runners).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'

# Desktop PowerShell 5.1 ensures consistent Win32/CIM behavior.
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $ps51 = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $ps51 -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -ExePath $ExePath
    exit $LASTEXITCODE
}

$resolvedExe = (Resolve-Path $ExePath).Path
if (-not (Test-Path $resolvedExe)) {
    throw "Executable not found: $resolvedExe"
}

# Verify the binary is an x64 (AMD64, Machine = 0x8664) PE executable.
$fs = [System.IO.File]::OpenRead($resolvedExe)
try {
    $br = New-Object System.IO.BinaryReader($fs)
    $fs.Position = 0x3C
    $peOffset = $br.ReadInt32()
    $fs.Position = $peOffset
    $peSig = $br.ReadUInt32()
    if ($peSig -ne 0x00004550) {
        throw ("Invalid PE signature 0x{0:X8} on {1}" -f $peSig, $resolvedExe)
    }
    $machine = $br.ReadUInt16()
    if ($machine -ne 0x8664) {
        throw ("Expected x64 PE Machine=0x8664, got 0x{0:X4} on {1}" -f $machine, $resolvedExe)
    }
}
finally {
    $fs.Dispose()
}

$osInfo = Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, OSArchitecture
$hostArch = [string]$env:PROCESSOR_ARCHITECTURE
Write-Host ("Host OS: {0} | Version={1} | OSArchitecture={2} | PROCESSOR_ARCHITECTURE={3}" -f $osInfo.Caption, $osInfo.Version, $osInfo.OSArchitecture, $hostArch)

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class SmokeWin32Helper
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public const uint WM_CLOSE = 0x0010;

    public static IntPtr FindMainWindow(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            uint winPid;
            GetWindowThreadProcessId(hWnd, out winPid);
            if (winPid != (uint)pid || !IsWindowVisible(hWnd)) return true;

            var cls = new StringBuilder(256);
            GetClassName(hWnd, cls, cls.Capacity);
            if (cls.ToString() == "#32770") return true;

            var title = new StringBuilder(512);
            GetWindowText(hWnd, title, title.Capacity);
            if (title.Length > 0)
            {
                found = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@

$profileDir = Join-Path ([System.IO.Path]::GetTempPath()) ("mp_smoke_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $profileDir | Out-Null

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $resolvedExe
$psi.WorkingDirectory = Split-Path -Parent $resolvedExe
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.EnvironmentVariables['MEDIAPLAYER_DATA_DIR'] = $profileDir

$proc = New-Object System.Diagnostics.Process
$proc.StartInfo = $psi

try {
    [void]$proc.Start()
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()

    $dbPath = Join-Path $profileDir 'playlist.db'
    $logPath = Join-Path $profileDir 'Logs\app.log'
    $settingsPath = Join-Path $profileDir 'settings.json'

    $mainHwnd = [IntPtr]::Zero
    $ready = $false
    $hasDb = $false
    $responding = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(90)

    while ([DateTime]::UtcNow -lt $deadline) {
        $proc.Refresh()
        if ($proc.HasExited) {
            $errText = ''
            try { if ($stderrTask.Wait(1000)) { $errText = $stderrTask.Result.Trim() } } catch { }
            throw "MediaPlayer.exe exited prematurely with code $($proc.ExitCode). Stderr: $errText"
        }

        if ($mainHwnd -eq [IntPtr]::Zero) {
            $mainHwnd = [SmokeWin32Helper]::FindMainWindow($proc.Id)
        }
        $responding = $proc.Responding
        $hasDb = Test-Path $dbPath
        if (-not $ready -and (Test-Path $logPath)) {
            try {
                $fsLog = [System.IO.File]::Open($logPath, 'Open', 'Read', 'ReadWrite')
                try {
                    $sr = New-Object System.IO.StreamReader($fsLog)
                    $logTxt = $sr.ReadToEnd()
                    $ready = $logTxt.Contains('MainForm ready')
                }
                finally {
                    $fsLog.Dispose()
                }
            }
            catch { }
        }

        if ($mainHwnd -ne [IntPtr]::Zero -and $responding -and $hasDb -and $ready) {
            break
        }
        Start-Sleep -Milliseconds 250
    }

    if ($mainHwnd -eq [IntPtr]::Zero -or -not $responding -or -not $hasDb -or -not $ready) {
        throw "Timed out waiting 90s for ready window (hwnd=$mainHwnd, responding=$responding, hasDb=$hasDb, ready=$ready)."
    }

    if (-not [SmokeWin32Helper]::PostMessage($mainHwnd, [SmokeWin32Helper]::WM_CLOSE, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw "PostMessage(WM_CLOSE) failed."
    }

    if (-not $proc.WaitForExit(20000)) {
        throw "MediaPlayer.exe did not exit cleanly within 20s after WM_CLOSE."
    }
    if ($proc.ExitCode -ne 0) {
        throw "MediaPlayer.exe exited with non-zero code $($proc.ExitCode)."
    }
    if (-not (Test-Path $settingsPath)) {
        throw "Expected settings.json after clean exit at $settingsPath."
    }

    $settings = Get-Content -Path $settingsPath -Encoding UTF8 | ConvertFrom-Json
    if ([string]$settings.SettingsVersion -ne '6') {
        throw "Expected SettingsVersion == '6', got '$($settings.SettingsVersion)'."
    }

    Write-Host ("SMOKE_PASS=True EXIT=0 PE_MACHINE=0x8664 OS_ARCH={0} SETTINGS_VER={1}" -f $osInfo.OSArchitecture, $settings.SettingsVersion)
}
finally {
    try {
        if (-not $proc.HasExited) {
            $proc.Kill()
            $proc.WaitForExit(5000) | Out-Null
        }
    }
    catch { }
    $proc.Dispose()
    try {
        if (Test-Path $profileDir) {
            Remove-Item -Path $profileDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    catch { }
}
