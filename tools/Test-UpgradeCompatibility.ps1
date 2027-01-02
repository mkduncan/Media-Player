<#
.SYNOPSIS
    Runs published baseline release zips (v1.10.0, v1.11.0, v1.12.0, v1.12.1, v1.13.0) through the real UI
    to save settings, bookmarks, and resume positions, then opens that exact profile in
    the new build and verifies every setting, bookmark, and resume position survives.
    Also runs the 7-mode damage-recovery matrix on real upgraded v1.10.0 and v1.13.0 databases
    versus a fresh database using the packaged executable, and checks that what was seen
    survives going back to the published v1.20.0 and forward again, and so does the own order of the list
    after v1.21.0 added a video and removed one.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NewExePath,
    [string]$Repository = 'mkduncan/Media-Player',
    [string[]]$BaselineTags = @('v1.10.0', 'v1.11.0', 'v1.12.0', 'v1.12.1', 'v1.13.0'),
    [switch]$DamageMatrixOnly,
    [switch]$WatchHistoryOnly,
    [string]$LogFile = ''
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$helperSource = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class UpgradeUiaHelper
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
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    private const uint WM_GETTEXT = 0x000D;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public InputUnion u; }

    private static INPUT MakeKey(ushort vk, bool up)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0u;
        if (vk >= 0x21 && vk <= 0x2E) flags |= KEYEVENTF_EXTENDEDKEY;
        var input = new INPUT { type = INPUT_KEYBOARD };
        input.u.ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero };
        return input;
    }

    private static void Emit(INPUT[] inputs, string label)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != inputs.Length) throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed: " + label);
    }

    public static void SendKey(ushort vk) { Emit(new[] { MakeKey(vk, false), MakeKey(vk, true) }, "key " + vk); }
    public static void SendCtrlKey(ushort vk) { Emit(new[] { MakeKey(VK_CONTROL, false), MakeKey(vk, false), MakeKey(vk, true), MakeKey(VK_CONTROL, true) }, "Ctrl+" + vk); }
    public static void SendAltKey(ushort vk) { Emit(new[] { MakeKey(VK_MENU, false), MakeKey(vk, false), MakeKey(vk, true), MakeKey(VK_MENU, true) }, "Alt+" + vk); }
    public static void SendShiftKey(ushort vk) { Emit(new[] { MakeKey(VK_SHIFT, false), MakeKey(vk, false), MakeKey(vk, true), MakeKey(VK_SHIFT, true) }, "Shift+" + vk); }
    public static void SendCtrlShiftKey(ushort vk) { Emit(new[] { MakeKey(VK_CONTROL, false), MakeKey(VK_SHIFT, false), MakeKey(vk, false), MakeKey(vk, true), MakeKey(VK_SHIFT, true), MakeKey(VK_CONTROL, true) }, "Ctrl+Shift+" + vk); }

    public static string GetControlText(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(256);
        SendMessage(hWnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb);
        return sb.ToString();
    }

    public sealed class WinInfo
    {
        public IntPtr Hwnd;
        public string ClassName;
        public string Title;
    }

    public static List<WinInfo> GetVisibleWindowsForProcess(int pid)
    {
        var list = new List<WinInfo>();
        EnumWindows((hWnd, _) =>
        {
            uint winPid;
            GetWindowThreadProcessId(hWnd, out winPid);
            if (winPid != (uint)pid || !IsWindowVisible(hWnd)) return true;
            var cls = new StringBuilder(256);
            GetClassName(hWnd, cls, cls.Capacity);
            var title = new StringBuilder(512);
            GetWindowText(hWnd, title, title.Capacity);
            list.Add(new WinInfo { Hwnd = hWnd, ClassName = cls.ToString(), Title = title.ToString() });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static IntPtr FindMainWindow(int pid)
    {
        foreach (var w in GetVisibleWindowsForProcess(pid))
        {
            if (w.ClassName != "#32770" && !string.IsNullOrEmpty(w.Title)) return w.Hwnd;
        }
        return IntPtr.Zero;
    }
}
'@

if (-not ('UpgradeUiaHelper' -as [type])) {
    Add-Type -TypeDefinition $helperSource -Language CSharp
}

$logLines = New-Object System.Collections.Generic.List[string]
function Write-UpgLog {
    param([string]$Message)
    $line = "$(Get-Date -Format 'HH:mm:ss.fff') [UPGRADE] $Message"
    $logLines.Add($line)
    Write-Host $line
}

function Convert-ClockToSeconds {
    param([string]$Text)
    if ($Text -match '^(\d+):(\d{2})(?::(\d{2}))?$') {
        if ($Matches[3]) {
            return [int]$Matches[1] * 3600 + [int]$Matches[2] * 60 + [int]$Matches[3]
        }
        return [int]$Matches[1] * 60 + [int]$Matches[2]
    }
    return -1
}

function Get-ElapsedAndDuration {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $elCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Elapsed time')
    $durCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Total duration')
    $elNode = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $elCond)
    $durNode = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $durCond)
    $elTxt = ''
    $durTxt = ''
    if ($elNode) {
        $h = [IntPtr]$elNode.Current.NativeWindowHandle
        if ($h -ne [IntPtr]::Zero) { $elTxt = [UpgradeUiaHelper]::GetControlText($h).Trim() }
    }
    if ($durNode) {
        $h = [IntPtr]$durNode.Current.NativeWindowHandle
        if ($h -ne [IntPtr]::Zero) { $durTxt = [UpgradeUiaHelper]::GetControlText($h).Trim() }
    }
    return [pscustomobject]@{
        Elapsed  = (Convert-ClockToSeconds $elTxt)
        Duration = (Convert-ClockToSeconds $durTxt)
        Raw      = "$elTxt / $durTxt"
    }
}

function Get-StatusBarTexts {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $sbCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::StatusBar)
    $sb = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $sbCond)
    if (-not $sb) { return @() }
    $txtCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($ch in $sb.FindAll([System.Windows.Automation.TreeScope]::Descendants, $txtCond)) {
        try {
            $n = [string]$ch.Current.Name
            if (-not [string]::IsNullOrWhiteSpace($n)) { $out.Add($n.Trim()) }
        }
        catch { }
    }
    return $out.ToArray()
}

function Wait-StatusBarContains {
    param([System.Windows.Automation.AutomationElement]$MainEl, [string]$Substring, [int]$TimeoutMs = 8000, [string]$Context = '')
    $dl = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    $last = ''
    while ([DateTime]::UtcNow -lt $dl) {
        $items = Get-StatusBarTexts -MainEl $MainEl
        $last = $items -join ' || '
        foreach ($it in $items) {
            if ($it.IndexOf($Substring, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return $it }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for status bar to contain '$Substring' ($Context). Last: [$last]"
}

function Wait-AppReady {
    param([System.Diagnostics.Process]$Proc, [string]$ProfileDir, [int]$MinReadyCount = 1, [int]$TimeoutSeconds = 60)
    $logPath = Join-Path (Join-Path $ProfileDir 'Logs') 'app.log'
    $dl = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $dl) {
        if ($Proc.HasExited) { throw "MediaPlayer.exe exited prematurely with code $($Proc.ExitCode)." }
        $readyCount = 0
        if (Test-Path -LiteralPath $logPath) {
            $raw = Get-Content -LiteralPath $logPath -Raw -ErrorAction SilentlyContinue
            if ($raw) {
                $readyCount = [regex]::Matches($raw, 'MainForm ready').Count
            }
        }
        if ($readyCount -ge $MinReadyCount) {
            $hwnd = [UpgradeUiaHelper]::FindMainWindow($Proc.Id)
            if ($hwnd -ne [IntPtr]::Zero) {
                return $hwnd
            }
        }
        Start-Sleep -Milliseconds 50
    }
    throw "Timed out waiting for MainForm ready count >= $MinReadyCount in $ProfileDir."
}

function Close-AppCleanly {
    param([System.Diagnostics.Process]$Proc, [string]$Label)
    if (-not $Proc -or $Proc.HasExited) { return }
    [void]$Proc.CloseMainWindow()
    if (-not $Proc.WaitForExit(15000)) {
        $Proc.Kill()
        throw "[$Label] MediaPlayer.exe did not exit cleanly within 15s."
    }
    if ($Proc.ExitCode -ne 0) {
        throw "[$Label] MediaPlayer.exe exited with code $($Proc.ExitCode)."
    }
}

function Find-NamedControl {
    param([System.Windows.Automation.AutomationElement]$MainEl, [string]$Name, [System.Windows.Automation.ControlType]$ControlType = $null)
    $cond = if ($ControlType) {
        New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ControlType))
        )
    }
    else {
        New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    return $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-PopupMenuItems {
    param([IntPtr]$MainHwnd, [int]$ProcessId, [System.Collections.Generic.HashSet[IntPtr]]$ExcludeHwnds)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
    $list = New-Object System.Collections.Generic.List[object]
    foreach ($win in [UpgradeUiaHelper]::GetVisibleWindowsForProcess($ProcessId)) {
        if ($win.Hwnd -eq [IntPtr]::Zero -or $win.Hwnd -eq $MainHwnd -or $win.ClassName -eq '#32770') { continue }
        if ($ExcludeHwnds -and $ExcludeHwnds.Contains($win.Hwnd)) { continue }
        try {
            $el = [System.Windows.Automation.AutomationElement]::FromHandle($win.Hwnd)
            if (-not $el) { continue }
            $items = $el.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
            if ($items.Count -gt 0) {
                $names = New-Object System.Collections.Generic.List[string]
                $elems = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
                foreach ($it in $items) {
                    $names.Add([string]$it.Current.Name)
                    $elems.Add($it)
                }
                $list.Add([pscustomobject]@{ Hwnd = $win.Hwnd; Names = $names; Elements = $elems })
            }
        }
        catch { }
    }
    return $list
}

function Open-ShowTicksMenuItem {
    param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$Label)
    $stopBtn = Find-NamedControl -MainEl $MainEl -Name 'Stop' -ControlType ([System.Windows.Automation.ControlType]::Button)
    if ($stopBtn) {
        [void][UpgradeUiaHelper]::SetForegroundWindow($Hwnd)
        try { $stopBtn.SetFocus() } catch { }
        Start-Sleep -Milliseconds 60
    }
    [void][UpgradeUiaHelper]::SetForegroundWindow($Hwnd)
    [UpgradeUiaHelper]::SendAltKey(0x50) # Alt+P -> Playback menu
    $pbPopup = $null
    $dl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dl) {
        $pbPopup = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null | Where-Object { $_.Names -contains 'Bookmarks' } | Select-Object -First 1
        if ($pbPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $pbPopup) { throw "[$Label] Alt+P did not open Playback menu." }
    $bmIdx = -1
    for ($i = 0; $i -lt $pbPopup.Names.Count; $i++) { if ($pbPopup.Names[$i] -eq 'Bookmarks') { $bmIdx = $i; break } }
    for ($k = 0; $k -lt 30; $k++) {
        if ($pbPopup.Elements[$bmIdx].Current.HasKeyboardFocus) { break }
        [UpgradeUiaHelper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    Start-Sleep -Milliseconds 80
    [UpgradeUiaHelper]::SendKey(0x27) # Right -> Bookmarks submenu
    $exclude = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$exclude.Add($pbPopup.Hwnd)
    $subPopup = $null
    $subDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $subDl) {
        $subPopup = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $exclude | Where-Object { $_.Names -contains 'Show Seek Bar Bookmark Ticks' } | Select-Object -First 1
        if ($subPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $subPopup) { throw "[$Label] Bookmarks submenu missing 'Show Seek Bar Bookmark Ticks'." }
    $tickIdx = -1
    for ($i = 0; $i -lt $subPopup.Names.Count; $i++) { if ($subPopup.Names[$i] -eq 'Show Seek Bar Bookmark Ticks') { $tickIdx = $i; break } }
    for ($k = 0; $k -lt 20; $k++) {
        if ($subPopup.Elements[$tickIdx].Current.HasKeyboardFocus) { break }
        [UpgradeUiaHelper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    return $subPopup.Elements[$tickIdx]
}

function Add-BookmarkViaUi {
    param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$BookmarkName, [string]$Label)
    $stopBtn = Find-NamedControl -MainEl $MainEl -Name 'Stop' -ControlType ([System.Windows.Automation.ControlType]::Button)
    if (-not $stopBtn) { throw "[$Label] Missing 'Stop' button before Ctrl+D." }
    [void][UpgradeUiaHelper]::SetForegroundWindow($Hwnd)
    $stopBtn.SetFocus()
    Start-Sleep -Milliseconds 80
    $sec = (Get-ElapsedAndDuration -MainEl $MainEl).Elapsed
    [UpgradeUiaHelper]::SendCtrlKey(0x44) # Ctrl+D -> Add Bookmark dialog
    $addWin = $null
    $dl = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $dl) {
        $addWin = [UpgradeUiaHelper]::GetVisibleWindowsForProcess($PidVal) |
            Where-Object { $_.Hwnd -ne $Hwnd -and $_.Title -eq 'Add Bookmark' } | Select-Object -First 1
        if ($addWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $addWin) { throw "[$Label] Ctrl+D did not open 'Add Bookmark' dialog." }
    Start-Sleep -Milliseconds 100
    $addEl = [System.Windows.Automation.AutomationElement]::FromHandle($addWin.Hwnd)
    $nameBox = Find-NamedControl -MainEl $addEl -Name 'Bookmark name' -ControlType ([System.Windows.Automation.ControlType]::Edit)
    if (-not $nameBox) { throw "[$Label] Missing 'Bookmark name' Edit box in Add Bookmark dialog." }
    $valPat = $nameBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $valPat.SetValue($BookmarkName)
    Start-Sleep -Milliseconds 60
    [void][UpgradeUiaHelper]::SetForegroundWindow($addWin.Hwnd)
    [UpgradeUiaHelper]::SendKey(0x0D) # Enter
    [void](Wait-StatusBarContains -MainEl $MainEl -Substring "Added bookmark: $BookmarkName" -Context "$Label add $BookmarkName")
    Start-Sleep -Milliseconds 150
    return $sec
}

function Get-SeekBarValue {
    param([System.Windows.Automation.AutomationElement]$MainEl, [string]$Label = '')
    $seekEl = Find-NamedControl -MainEl $MainEl -Name 'Seek' -ControlType ([System.Windows.Automation.ControlType]::Slider)
    if (-not $seekEl) { throw "[$Label] Could not find 'Seek' slider to read ValuePattern." }
    $vpObj = $null
    if (-not $seekEl.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vpObj)) {
        $supported = ($seekEl.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ','
        throw "[$Label] 'Seek' slider does not expose ValuePattern (supported: $supported)."
    }
    $raw = [string]([System.Windows.Automation.ValuePattern]$vpObj).Current.Value
    $parsed = 0.0
    if (-not [double]::TryParse($raw, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -or
        [double]::IsNaN($parsed) -or [double]::IsInfinity($parsed)) {
        throw "[$Label] 'Seek' slider ValuePattern returned empty or non-numeric value '$raw'."
    }
    return $parsed
}

function Ensure-Paused {
    param([IntPtr]$Hwnd, [System.Windows.Automation.AutomationElement]$MainEl, [string]$Label = '')
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $t0 = (Get-ElapsedAndDuration -MainEl $MainEl).Elapsed
        $rv0 = Get-SeekBarValue -MainEl $MainEl -Label $Label
        $playBtn0 = Find-NamedControl -MainEl $MainEl -Name 'Play' -ControlType ([System.Windows.Automation.ControlType]::Button)
        Start-Sleep -Milliseconds 600
        $t1 = (Get-ElapsedAndDuration -MainEl $MainEl).Elapsed
        $rv1 = Get-SeekBarValue -MainEl $MainEl -Label $Label
        $playBtn1 = Find-NamedControl -MainEl $MainEl -Name 'Play' -ControlType ([System.Windows.Automation.ControlType]::Button)
        if ($t1 -eq $t0 -and $null -ne $rv0 -and $null -ne $rv1 -and $rv0 -eq $rv1 -and $playBtn0 -and $playBtn1) {
            return $t1
        }
        $stopBtn = Find-NamedControl -MainEl $MainEl -Name 'Stop' -ControlType ([System.Windows.Automation.ControlType]::Button)
        if ($stopBtn) {
            [void][UpgradeUiaHelper]::SetForegroundWindow($Hwnd)
            try { $stopBtn.SetFocus() } catch { }
            Start-Sleep -Milliseconds 60
        }
        [void][UpgradeUiaHelper]::SetForegroundWindow($Hwnd)
        [UpgradeUiaHelper]::SendCtrlKey(0x50) # Ctrl+P -> pause
        Start-Sleep -Milliseconds 350
    }
    $tFinal0 = (Get-ElapsedAndDuration -MainEl $MainEl).Elapsed
    $rvFinal0 = Get-SeekBarValue -MainEl $MainEl -Label $Label
    Start-Sleep -Milliseconds 600
    $tFinal1 = (Get-ElapsedAndDuration -MainEl $MainEl).Elapsed
    $rvFinal1 = Get-SeekBarValue -MainEl $MainEl -Label $Label
    $playFinal = Find-NamedControl -MainEl $MainEl -Name 'Play' -ControlType ([System.Windows.Automation.ControlType]::Button)
    if ($tFinal1 -ne $tFinal0 -or $null -eq $rvFinal0 -or $null -eq $rvFinal1 -or $rvFinal0 -ne $rvFinal1 -or -not $playFinal) {
        throw "[$Label] Could not confirm paused state (elapsed ${tFinal0}s -> ${tFinal1}s, seekVal $rvFinal0 -> $rvFinal1, playButton=$([bool]$playFinal))."
    }
    return $tFinal1
}

function Read-PlaylistDbState {
    param([string]$DbPath)
    $py = @'
import json, sqlite3, sys
con = sqlite3.connect(sys.argv[1])
try:
    ver = con.execute("PRAGMA user_version;").fetchone()[0]
    bms = [{"name": r[0], "pos_ms": int(r[1])} for r in con.execute("SELECT Name, PositionMs FROM Bookmarks ORDER BY PositionMs ASC, Id ASC;").fetchall()]
    pos = [int(r[0]) for r in con.execute("SELECT PositionMs FROM PlaybackPositions;").fetchall()]
    has_tp = con.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MediaTrackPreferences';").fetchone()[0] > 0
    if has_tp:
        tps = [{
            "file_path": r[0],
            "audio_id": r[1],
            "audio_idx": r[2],
            "audio_name": r[3],
            "sub_id": r[4],
            "sub_idx": r[5],
            "sub_name": r[6],
            "ext_sub": r[7],
            "audio_delay": int(r[8]),
            "sub_delay": int(r[9]),
            "fp": r[10],
        } for r in con.execute("SELECT FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName, SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs, ContentFingerprint FROM MediaTrackPreferences ORDER BY FilePath ASC;").fetchall()]
    else:
        tps = []
    seen = []
    if con.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='WatchHistory';").fetchone()[0] > 0:
        seen = [{"file_path": r[0], "seen": int(r[1]), "last_played": r[2], "fp": r[3]} for r in con.execute("SELECT FilePath, Seen, LastPlayedUtc, ContentFingerprint FROM WatchHistory ORDER BY FilePath ASC;").fetchall()]
finally:
    con.close()
print(json.dumps({"user_version": int(ver), "bookmarks": bms, "positions": pos, "track_prefs": tps, "seen": seen}))
'@
    $raw = ($py | & python - $DbPath)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($raw)) {
        throw "Failed to inspect playlist.db at $DbPath (exit=$LASTEXITCODE)."
    }
    return ($raw | ConvertFrom-Json)
}

$resolvedNewExe = (Resolve-Path -LiteralPath $NewExePath).Path
$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repoRoot = Split-Path -Parent $scriptDir
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("UpgradeCompat_" + [Guid]::NewGuid().ToString('N'))
$prevDataDir = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', 'Process')
$spawnedProcs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]

New-Item -ItemType Directory -Force -Path $workRoot | Out-Null
try {
    # Build one 24-second 3-chapter MP4 clip matching Test-CleanProfileUia.ps1.
    $mediaDir = Join-Path $workRoot 'media'
    New-Item -ItemType Directory -Force -Path $mediaDir | Out-Null
    $chapterMeta = Join-Path $workRoot 'chapters.ffmeta'
    $metaText = @(
        ';FFMETADATA1',
        '[CHAPTER]', 'TIMEBASE=1/1000', 'START=0', 'END=8000', 'title=Opening',
        '[CHAPTER]', 'TIMEBASE=1/1000', 'START=8000', 'END=16000', 'title=Middle',
        '[CHAPTER]', 'TIMEBASE=1/1000', 'START=16000', 'END=24000', 'title=Finale'
    ) -join "`n"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($chapterMeta, $metaText + "`n", $utf8NoBom)
    $chapterVideo = Join-Path $mediaDir 'upgrade_chapters.mp4'
    & ffmpeg -y -loglevel error -f lavfi -i testsrc=size=320x240:rate=5:duration=24 -i $chapterMeta -map_metadata 1 -c:v libx264 -pix_fmt yuv420p -g 5 -movflags +faststart $chapterVideo
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $chapterVideo)) {
        throw "Failed to generate 3-chapter clip via ffmpeg (exit $LASTEXITCODE)."
    }

    $bm1Name = 'Upgrade Intro'
    $bm2Name = 'Upgrade Middle'
    $checksumScript = Join-Path $repoRoot 'tools\Test-ReleaseZipChecksum.ps1'

    if ($DamageMatrixOnly) {
        $BaselineTags = @('v1.10.0', 'v1.13.0')
    }
    if ($WatchHistoryOnly) {
        $BaselineTags = @()
    }

    foreach ($tag in $BaselineTags) {
        $ver = $tag.TrimStart('v')
        $tokenTag = $tag.ToUpperInvariant().Replace('.', '')
        Write-UpgLog "=== Testing upgrade $tag -> new build ==="

        $dlDir = Join-Path $workRoot "dl-$ver"
        $extractDir = Join-Path $workRoot "exe-$ver"
        $profileDir = Join-Path $workRoot "upgrade-$ver"
        New-Item -ItemType Directory -Force -Path $dlDir, $extractDir, $profileDir | Out-Null

        $zipName = "MediaPlayer-$ver-win-x64.zip"
        & gh release download $tag --repo $Repository --pattern $zipName --pattern 'SHA256SUMS.txt' --dir $dlDir
        if ($LASTEXITCODE -ne 0) { throw "gh release download $tag failed (exit $LASTEXITCODE)." }
        & pwsh -NoProfile -File $checksumScript -ZipPath (Join-Path $dlDir $zipName) -ChecksumsPath (Join-Path $dlDir 'SHA256SUMS.txt')
        if ($LASTEXITCODE -ne 0) { throw "Checksum verification failed for $tag (exit $LASTEXITCODE)." }
        Expand-Archive -LiteralPath (Join-Path $dlDir $zipName) -DestinationPath $extractDir -Force
        $oldExe = Join-Path $extractDir 'MediaPlayer.exe'
        if (-not (Test-Path -LiteralPath $oldExe)) { throw "MediaPlayer.exe missing from $tag zip." }

        if ($DamageMatrixOnly) {
            [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $profileDir, 'Process')
            $pOldDmg = Start-Process -FilePath $oldExe -PassThru
            $spawnedProcs.Add($pOldDmg)
            [void](Wait-AppReady -Proc $pOldDmg -ProfileDir $profileDir -MinReadyCount 1 -TimeoutSeconds 60)
            Close-AppCleanly -Proc $pOldDmg -Label "$tag-seed"

            $pNewDmg = Start-Process -FilePath $resolvedNewExe -PassThru
            $spawnedProcs.Add($pNewDmg)
            [void](Wait-AppReady -Proc $pNewDmg -ProfileDir $profileDir -MinReadyCount 2 -TimeoutSeconds 60)
            Close-AppCleanly -Proc $pNewDmg -Label "$tag-upgrade"

            $snapPath = Join-Path $workRoot "snapshot-$tag.db"
            Copy-Item -LiteralPath (Join-Path $profileDir 'playlist.db') -Destination $snapPath -Force
            $snapWal = Join-Path $profileDir 'playlist.db-wal'
            if (Test-Path -LiteralPath $snapWal) {
                Copy-Item -LiteralPath $snapWal -Destination ($snapPath + '-wal') -Force
            }
            Write-UpgLog "[$tag] Upgraded snapshot saved for damage matrix."
            continue
        }

        # Phase A: Save settings, bookmarks, and resume position through the OLD version's real UI.
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $profileDir, 'Process')
        $pOld = Start-Process -FilePath $oldExe -ArgumentList "`"$chapterVideo`"" -PassThru
        $spawnedProcs.Add($pOld)
        $hwndOld = Wait-AppReady -Proc $pOld -ProfileDir $profileDir -MinReadyCount 1 -TimeoutSeconds 60
        $mainOld = [System.Windows.Automation.AutomationElement]::FromHandle($hwndOld)

        $durDl = [DateTime]::UtcNow.AddSeconds(20)
        $loaded = $false
        while ([DateTime]::UtcNow -lt $durDl) {
            if ((Get-ElapsedAndDuration -MainEl $mainOld).Duration -ge 20) { $loaded = $true; break }
            Start-Sleep -Milliseconds 150
        }
        if (-not $loaded) { throw "[$tag] Clip did not load duration >= 20s in $tag." }

        # Lower volume 100% -> 45% via Ctrl+Down (5% per step), verifying ValuePattern after each key.
        # WinForms TrackBar exposes ValuePattern (not RangeValuePattern) in UI Automation.
        $volOld = Find-NamedControl -MainEl $mainOld -Name 'Volume' -ControlType ([System.Windows.Automation.ControlType]::Slider)
        if (-not $volOld) { throw "[$tag] Could not find 'Volume' Slider control." }
        $volPatObj = $null
        if (-not $volOld.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$volPatObj)) {
            $supported = ($volOld.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ','
            throw "[$tag] 'Volume' Slider does not expose ValuePattern (supported: $supported)."
        }
        $volVp = [System.Windows.Automation.ValuePattern]$volPatObj
        $readVol = {
            $raw = [string]$volVp.Current.Value
            $parsed = 0.0
            if (-not [double]::TryParse($raw, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
                throw "[$tag] Could not parse 'Volume' ValuePattern value '$raw'."
            }
            return [int][Math]::Round($parsed)
        }
        $plEl = Find-NamedControl -MainEl $mainOld -Name 'Playlist'
        if (-not $plEl) { throw "[$tag] Could not find 'Playlist' control." }
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndOld)
        $plEl.SetFocus()
        Start-Sleep -Milliseconds 100
        $curVol = & $readVol
        for ($i = 0; $i -lt 30 -and $curVol -ne 45; $i++) {
            $prevVol = $curVol
            $stepVk = if ($curVol -gt 45) { 0x28 } else { 0x26 } # Ctrl+Down / Ctrl+Up
            [UpgradeUiaHelper]::SendCtrlKey($stepVk)
            $stepDl = [DateTime]::UtcNow.AddMilliseconds(400)
            while ([DateTime]::UtcNow -lt $stepDl) {
                $curVol = & $readVol
                if ($curVol -ne $prevVol) { break }
                Start-Sleep -Milliseconds 25
            }
            if ($curVol -eq $prevVol) {
                [void][UpgradeUiaHelper]::SetForegroundWindow($hwndOld)
                $plEl.SetFocus()
                Start-Sleep -Milliseconds 60
            }
        }
        if ($curVol -ne 45) {
            throw "[$tag] Could not set volume to 45% via Ctrl+Down/Ctrl+Up (final=$curVol)."
        }
        Write-UpgLog "[$tag] Volume verified at $curVol% via ValuePattern."

        # Toggle Shuffle and Repeat via UIA InvokePattern.
        $shuffleBtn = Find-NamedControl -MainEl $mainOld -Name 'Shuffle' -ControlType ([System.Windows.Automation.ControlType]::Button)
        $repeatBtn = Find-NamedControl -MainEl $mainOld -Name 'Repeat' -ControlType ([System.Windows.Automation.ControlType]::Button)
        if (-not $shuffleBtn -or -not $repeatBtn) { throw "[$tag] Missing Shuffle or Repeat button." }
        ($shuffleBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        Start-Sleep -Milliseconds 80
        ($repeatBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        Start-Sleep -Milliseconds 80

        # Mute via M key on Stop button.
        $stopOld = Find-NamedControl -MainEl $mainOld -Name 'Stop' -ControlType ([System.Windows.Automation.ControlType]::Button)
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndOld)
        $stopOld.SetFocus()
        Start-Sleep -Milliseconds 80
        [UpgradeUiaHelper]::SendKey(0x4D) # M
        $unmuteDl = [DateTime]::UtcNow.AddSeconds(5)
        $mutedOk = $false
        while ([DateTime]::UtcNow -lt $unmuteDl) {
            if (Find-NamedControl -MainEl $mainOld -Name 'Unmute' -ControlType ([System.Windows.Automation.ControlType]::Button)) {
                $mutedOk = $true; break
            }
            Start-Sleep -Milliseconds 100
        }
        if (-not $mutedOk) { throw "[$tag] M key did not toggle Mute -> Unmute." }

        # On v1.12.0, v1.12.1, and v1.13.0, toggle Show Seek Bar Bookmark Ticks OFF via keyboard.
        if ($tag -in @('v1.12.0', 'v1.12.1', 'v1.13.0')) {
            $tickElOld = Open-ShowTicksMenuItem -Hwnd $hwndOld -PidVal $pOld.Id -MainEl $mainOld -Label $tag
            $tpOld = $tickElOld.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ($tpOld.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
                throw "[$tag] Expected 'Show Seek Bar Bookmark Ticks' initially On, got $($tpOld.Current.ToggleState)."
            }
            [UpgradeUiaHelper]::SendKey(0x0D) # Enter -> toggle OFF
            Start-Sleep -Milliseconds 200
        }

        # Jump to Chapter 1 (~0s), add bookmark 1.
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndOld)
        $stopOld.SetFocus()
        Start-Sleep -Milliseconds 80
        [UpgradeUiaHelper]::SendCtrlShiftKey(0x50) # Ctrl+Shift+P
        $c1Dl = [DateTime]::UtcNow.AddSeconds(6)
        while ([DateTime]::UtcNow -lt $c1Dl) {
            if ((Get-ElapsedAndDuration -MainEl $mainOld).Elapsed -le 3) { break }
            Start-Sleep -Milliseconds 150
        }
        $bm1Sec = Add-BookmarkViaUi -Hwnd $hwndOld -PidVal $pOld.Id -MainEl $mainOld -BookmarkName $bm1Name -Label $tag

        # Jump to Chapter 2 (~8s), wait elapsed >= 6s, PAUSE cleanly, then add bookmark 2 right at resume point.
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndOld)
        $stopOld.SetFocus()
        Start-Sleep -Milliseconds 80
        [UpgradeUiaHelper]::SendCtrlShiftKey(0x4E) # Ctrl+Shift+N
        $c2Dl = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $c2Dl) {
            $curEl = (Get-ElapsedAndDuration -MainEl $mainOld).Elapsed
            if ($curEl -ge ($bm1Sec + 4) -and $curEl -ge 6) { break }
            Start-Sleep -Milliseconds 150
        }
        $pausedSec = Ensure-Paused -Hwnd $hwndOld -MainEl $mainOld -Label $tag
        if ($pausedSec -lt 6 -or $pausedSec -gt 18) {
            throw "[$tag] Expected paused elapsed in 6..18s before bookmark 2, got ${pausedSec}s."
        }
        $bm2Sec = Add-BookmarkViaUi -Hwnd $hwndOld -PidVal $pOld.Id -MainEl $mainOld -BookmarkName $bm2Name -Label $tag
        Close-AppCleanly -Proc $pOld -Label $tag

        $oldSettings = Get-Content -LiteralPath (Join-Path $profileDir 'settings.json') -Raw | ConvertFrom-Json
        if ([int]$oldSettings.VolumePercent -ne 45 -or $oldSettings.IsMuted -ne $true -or [int]$oldSettings.ShuffleMode -eq 0 -or [int]$oldSettings.LoopMode -eq 0) {
            throw "[$tag] Old settings mismatch: vol=$($oldSettings.VolumePercent) muted=$($oldSettings.IsMuted) shuffle=$($oldSettings.ShuffleMode) loop=$($oldSettings.LoopMode)"
        }
        if ($tag -in @('v1.12.0', 'v1.12.1', 'v1.13.0') -and $oldSettings.ShowSeekBarBookmarkTicks -ne $false) {
            throw "[$tag] Expected old $tag ShowSeekBarBookmarkTicks=false, got $($oldSettings.ShowSeekBarBookmarkTicks)."
        }
        $oldShuffle = [int]$oldSettings.ShuffleMode
        $oldLoop = [int]$oldSettings.LoopMode

        $oldDb = Read-PlaylistDbState -DbPath (Join-Path $profileDir 'playlist.db')
        $oldBms = $oldDb.bookmarks
        if ($oldBms.Count -ne 2 -or $oldBms[0].name -ne $bm1Name -or $oldBms[1].name -ne $bm2Name) {
            throw "[$tag] Old playlist.db bookmarks unexpected: $($oldBms | ConvertTo-Json -Compress)"
        }
        if ($oldDb.positions.Count -lt 1 -or [int64]$oldDb.positions[0] -lt 5000) {
            throw "[$tag] Old playlist.db resume position missing or < 5000ms: $($oldDb.positions -join ',')"
        }
        $oldResumeMs = [int64]$oldDb.positions[0]
        $oldResumeSec = [Math]::Round($oldResumeMs / 1000.0)
        Write-UpgLog "[$tag] Old profile saved: vol=45 muted=True shuffle=$oldShuffle loop=$oldLoop bm1=$($oldBms[0].pos_ms)ms bm2=$($oldBms[1].pos_ms)ms resume=${oldResumeMs}ms db_v=$($oldDb.user_version)"

        # Phase B: Launch the NEW build on that exact profile and verify everything survived live.
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $profileDir, 'Process')
        $pNew = Start-Process -FilePath $resolvedNewExe -ArgumentList "`"$chapterVideo`"" -PassThru
        $spawnedProcs.Add($pNew)
        $hwndNew = Wait-AppReady -Proc $pNew -ProfileDir $profileDir -MinReadyCount 2 -TimeoutSeconds 60
        $mainNew = [System.Windows.Automation.AutomationElement]::FromHandle($hwndNew)

        # Record the VERY FIRST non-zero position shown after upgrade and require it within 1.0s of the saved resume position.
        $resDl = [DateTime]::UtcNow.AddSeconds(20)
        $firstShownSec = -1
        while ([DateTime]::UtcNow -lt $resDl) {
            $curPos = (Get-ElapsedAndDuration -MainEl $mainNew).Elapsed
            if ($curPos -gt 0) {
                $firstShownSec = $curPos
                break
            }
            Start-Sleep -Milliseconds 50
        }
        if ($firstShownSec -le 0) {
            throw "[$tag] New build did not display any non-zero playback position within 20s (saved=${oldResumeSec}s)."
        }
        $savedSecExact = $oldResumeMs / 1000.0
        $resumeDelta = [Math]::Abs($firstShownSec - $savedSecExact)
        $inv = [System.Globalization.CultureInfo]::InvariantCulture
        Write-UpgLog "[$tag] First shown position after upgrade: ${firstShownSec}s (saved=$($savedSecExact.ToString('F3', $inv))s, delta=$($resumeDelta.ToString('F3', $inv))s)"
        if ($resumeDelta -gt 1.0) {
            throw "[$tag] First shown position after upgrade (${firstShownSec}s) differed from saved resume position ($($savedSecExact.ToString('F3', $inv))s) by $($resumeDelta.ToString('F3', $inv))s (> 1.0s)."
        }
        [void](Ensure-Paused -Hwnd $hwndNew -MainEl $mainNew -Label "$tag-new")

        # Verify Seek HelpText exposes the nearest saved bookmark at the resumed position (bm2).
        $seekNew = Find-NamedControl -MainEl $mainNew -Name 'Seek' -ControlType ([System.Windows.Automation.ControlType]::Slider)
        if (-not $seekNew) { throw "[$tag] New build missing Seek slider." }
        $helpDl = [DateTime]::UtcNow.AddSeconds(10)
        $helpOk = $false
        $lastHelp = ''
        while ([DateTime]::UtcNow -lt $helpDl) {
            $lastHelp = [string]$seekNew.Current.HelpText
            if ($lastHelp.Contains($bm2Name)) { $helpOk = $true; break }
            Start-Sleep -Milliseconds 150
        }
        if (-not $helpOk) { throw "[$tag] New build Seek HelpText missing nearest saved bookmark '$bm2Name': '$lastHelp'." }

        # Verify Muted + Volume 45% survived live via Unmute button and Volume HelpText.
        if (-not (Find-NamedControl -MainEl $mainNew -Name 'Unmute' -ControlType ([System.Windows.Automation.ControlType]::Button))) {
            throw "[$tag] New build did not keep Mute state ('Unmute' button missing)."
        }
        $volNew = Find-NamedControl -MainEl $mainNew -Name 'Volume' -ControlType ([System.Windows.Automation.ControlType]::Slider)
        if (-not $volNew -or [string]$volNew.Current.HelpText -ne 'Muted') {
            throw "[$tag] Expected new build Volume HelpText 'Muted', got '$($volNew.Current.HelpText)'."
        }
        $stopNew = Find-NamedControl -MainEl $mainNew -Name 'Stop' -ControlType ([System.Windows.Automation.ControlType]::Button)
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndNew)
        $stopNew.SetFocus()
        Start-Sleep -Milliseconds 80
        [UpgradeUiaHelper]::SendKey(0x4D) # M -> unmute to reveal 45%
        Start-Sleep -Milliseconds 150
        if ([string]$volNew.Current.HelpText -ne 'Volume 45%') {
            throw "[$tag] Expected new build Volume HelpText 'Volume 45%' after unmuting, got '$($volNew.Current.HelpText)'."
        }
        [UpgradeUiaHelper]::SendKey(0x4D) # M -> re-mute so IsMuted stays true
        Start-Sleep -Milliseconds 150
        if ([string]$volNew.Current.HelpText -ne 'Muted') {
            throw "[$tag] Expected new build Volume HelpText 'Muted' after re-muting, got '$($volNew.Current.HelpText)'."
        }

        # Verify Shift+F2 and F2 jump to both recovered bookmarks and update Seek HelpText.
        [void][UpgradeUiaHelper]::SetForegroundWindow($hwndNew)
        $stopNew.SetFocus()
        Start-Sleep -Milliseconds 80
        [UpgradeUiaHelper]::SendShiftKey(0x71) # Shift+F2
        $firstJumpStatus = Wait-StatusBarContains -MainEl $mainNew -Substring 'Jumped to bookmark: ' -Context "$tag new Shift+F2"
        if ($firstJumpStatus.Contains("Jumped to bookmark: $bm2Name")) {
            # Resumed position drifted past bm2 beyond FindAdjacent's 500 ms back-tolerance; step back once more to bm1.
            Start-Sleep -Milliseconds 150
            [UpgradeUiaHelper]::SendShiftKey(0x71) # Shift+F2 -> bm1
            [void](Wait-StatusBarContains -MainEl $mainNew -Substring "Jumped to bookmark: $bm1Name" -Context "$tag new Shift+F2 (2nd)")
        }
        elseif (-not $firstJumpStatus.Contains("Jumped to bookmark: $bm1Name")) {
            throw "[$tag] Shift+F2 jumped to unexpected bookmark status: '$firstJumpStatus'."
        }
        $p1Dl = [DateTime]::UtcNow.AddSeconds(6)
        $after1 = -1
        while ([DateTime]::UtcNow -lt $p1Dl) {
            $after1 = (Get-ElapsedAndDuration -MainEl $mainNew).Elapsed
            if ($after1 -ge 0 -and [Math]::Abs($after1 - $bm1Sec) -le 2) { break }
            Start-Sleep -Milliseconds 150
        }
        if ($after1 -lt 0 -or [Math]::Abs($after1 - $bm1Sec) -gt 2) {
            throw "[$tag] Shift+F2 did not jump near ${bm1Sec}s (got ${after1}s)."
        }
        $h1Dl = [DateTime]::UtcNow.AddSeconds(5)
        $h1Ok = $false
        $lastH1 = ''
        while ([DateTime]::UtcNow -lt $h1Dl) {
            $lastH1 = [string]$seekNew.Current.HelpText
            if ($lastH1.Contains($bm1Name)) { $h1Ok = $true; break }
            Start-Sleep -Milliseconds 150
        }
        if (-not $h1Ok) { throw "[$tag] Seek HelpText after Shift+F2 missing '$bm1Name': '$lastH1'." }

        [UpgradeUiaHelper]::SendKey(0x71) # F2 -> bm2
        [void](Wait-StatusBarContains -MainEl $mainNew -Substring "Jumped to bookmark: $bm2Name" -Context "$tag new F2")
        $p2Dl = [DateTime]::UtcNow.AddSeconds(6)
        $after2 = -1
        while ([DateTime]::UtcNow -lt $p2Dl) {
            $after2 = (Get-ElapsedAndDuration -MainEl $mainNew).Elapsed
            if ($after2 -ge 0 -and [Math]::Abs($after2 - $bm2Sec) -le 2) { break }
            Start-Sleep -Milliseconds 150
        }
        if ($after2 -lt 0 -or [Math]::Abs($after2 - $bm2Sec) -gt 2) {
            throw "[$tag] F2 did not jump near ${bm2Sec}s (got ${after2}s)."
        }
        $h2Dl = [DateTime]::UtcNow.AddSeconds(5)
        $h2Ok = $false
        $lastH2 = ''
        while ([DateTime]::UtcNow -lt $h2Dl) {
            $lastH2 = [string]$seekNew.Current.HelpText
            if ($lastH2.Contains($bm2Name)) { $h2Ok = $true; break }
            Start-Sleep -Milliseconds 150
        }
        if (-not $h2Ok) { throw "[$tag] Seek HelpText after F2 missing '$bm2Name': '$lastH2'." }

        # On v1.12.0, v1.12.1, and v1.13.0, confirm Show Seek Bar Bookmark Ticks stayed Off.
        if ($tag -in @('v1.12.0', 'v1.12.1', 'v1.13.0')) {
            $tickElNew = Open-ShowTicksMenuItem -Hwnd $hwndNew -PidVal $pNew.Id -MainEl $mainNew -Label "$tag-new"
            $tpNew = $tickElNew.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ($tpNew.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
                throw "[$tag] Expected 'Show Seek Bar Bookmark Ticks' to stay Off after upgrade, got $($tpNew.Current.ToggleState)."
            }
            [UpgradeUiaHelper]::SendKey(0x1B)
            Start-Sleep -Milliseconds 40
            [UpgradeUiaHelper]::SendKey(0x1B)
            Start-Sleep -Milliseconds 60
        }

        Close-AppCleanly -Proc $pNew -Label "$tag-new"

        $newSettings = Get-Content -LiteralPath (Join-Path $profileDir 'settings.json') -Raw | ConvertFrom-Json
        $expectedTicks = ($tag -notin @('v1.12.0', 'v1.12.1', 'v1.13.0'))
        if ([int]$newSettings.SettingsVersion -ne 11 -or
            [int]$newSettings.VolumePercent -ne 45 -or
            $newSettings.IsMuted -ne $true -or
            [int]$newSettings.ShuffleMode -ne $oldShuffle -or
            [int]$newSettings.LoopMode -ne $oldLoop -or
            $newSettings.ShowSeekBarBookmarkTicks -ne $expectedTicks) {
            throw "[$tag] Upgraded settings mismatch: v=$($newSettings.SettingsVersion) vol=$($newSettings.VolumePercent) muted=$($newSettings.IsMuted) shuffle=$($newSettings.ShuffleMode)/$oldShuffle loop=$($newSettings.LoopMode)/$oldLoop ticks=$($newSettings.ShowSeekBarBookmarkTicks)/$expectedTicks"
        }

        $newDb = Read-PlaylistDbState -DbPath (Join-Path $profileDir 'playlist.db')
        if ([int]$newDb.user_version -ne 11) {
            throw "[$tag] Expected upgraded playlist.db user_version=11, got $($newDb.user_version)."
        }
        $newBms = $newDb.bookmarks
        if ($newBms.Count -ne 2 -or
            $newBms[0].name -ne $oldBms[0].name -or $newBms[0].pos_ms -ne $oldBms[0].pos_ms -or
            $newBms[1].name -ne $oldBms[1].name -or $newBms[1].pos_ms -ne $oldBms[1].pos_ms) {
            throw "[$tag] Upgraded bookmarks mismatch: old=$($oldBms | ConvertTo-Json -Compress) new=$($newBms | ConvertTo-Json -Compress)"
        }
        if ($newDb.positions.Count -lt 1 -or [int64]$newDb.positions[0] -lt 5000) {
            throw "[$tag] Upgraded resume position missing or < 5000ms: $($newDb.positions -join ',')"
        }

        Write-UpgLog "UPGRADE_${tokenTag}_OK=True"

        if ($tag -in @('v1.10.0', 'v1.13.0')) {
            $snapPath = Join-Path $workRoot "snapshot-$tag.db"
            Copy-Item -LiteralPath (Join-Path $profileDir 'playlist.db') -Destination $snapPath -Force
            $snapWal = Join-Path $profileDir 'playlist.db-wal'
            if (Test-Path -LiteralPath $snapWal) {
                Copy-Item -LiteralPath $snapWal -Destination ($snapPath + '-wal') -Force
            }
        }
    }

    # Phase C: Run 7-mode damage-recovery matrix on real upgraded v1.10.0 and v1.13.0 DBs vs a fresh DB.
    $damageBaselines = @('v1.10.0', 'v1.13.0') | Where-Object { Test-Path -LiteralPath (Join-Path $workRoot "snapshot-$_.db") }
    if ($damageBaselines.Count -eq 2) {
        Write-UpgLog "=== Running 7-mode upgraded-DB damage recovery matrix (v1.10.0, v1.13.0 vs fresh) ==="
        $freshProfile = Join-Path $workRoot 'damage-fresh-seed'
        New-Item -ItemType Directory -Force -Path $freshProfile | Out-Null
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $freshProfile, 'Process')
        $pFresh = Start-Process -FilePath $resolvedNewExe -PassThru
        $spawnedProcs.Add($pFresh)
        [void](Wait-AppReady -Proc $pFresh -ProfileDir $freshProfile -MinReadyCount 1 -TimeoutSeconds 60)
        Close-AppCleanly -Proc $pFresh -Label 'damage-fresh-seed'
        $freshDbSeed = Join-Path $workRoot 'snapshot-fresh.db'
        Copy-Item -LiteralPath (Join-Path $freshProfile 'playlist.db') -Destination $freshDbSeed -Force

        $seedAndDamagePy = @'
import sqlite3, struct, sys

action = sys.argv[1]
db_path = sys.argv[2]

def checkpoint(path):
    con = sqlite3.connect(path)
    try:
        con.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    finally:
        con.close()

if action == "seed":
    clip_path = sys.argv[3]
    checkpoint(db_path)
    con = sqlite3.connect(db_path)
    try:
        con.execute("PRAGMA journal_mode=WAL;")
        for i in range(60):
            p = f"C:\\media\\filler_{i:04d}.mp4"
            con.execute("INSERT OR IGNORE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (?, ?, ?, ?, 1);",
                        (p, f"filler_{i:04d}.mp4", "C:\\media", 60000 + i))
        con.execute("DELETE FROM Bookmarks;")
        con.execute("DELETE FROM PlaybackPositions;")
        con.execute("INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (1, ?, ?, ?, ?, ?);",
                    (clip_path, "Damage Intro", 2345, "2026-12-22T10:00:00.0000000Z", "v2:100:aaaa"))
        con.execute("INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (2, ?, ?, ?, ?, ?);",
                    (clip_path, ("L" * 200) + "_END", 18765, "2026-12-22T10:05:00.0000000Z", "v2:100:aaaa"))
        con.execute("INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (?, ?, ?, ?, ?);",
                    (clip_path, 12345, 24000, "2026-12-22T10:10:00.0000000Z", "v2:100:aaaa"))
        con.execute("DELETE FROM WatchHistory;")
        con.execute("INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint) VALUES (?, 1, ?, ?, ?);",
                    (clip_path, "2026-12-22T10:10:00.0000000Z", "2026-12-22T10:10:00.0000000Z", "v2:100:aaaa"))
        con.execute("DELETE FROM MediaTrackPreferences;")
        con.execute("INSERT INTO MediaTrackPreferences (FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName, SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);",
                    (clip_path, 2, 1, "French", 4, 2, "English", "C:\\subs\\clip.srt", -150, 250, "2026-12-22T10:12:00.0000000Z", "v2:100:aaaa"))
        con.commit()
    finally:
        con.close()
    checkpoint(db_path)
    with open(db_path, "rb") as f:
        p1 = f.read(101)[100]
    print(f"0x{p1:02x}")
elif action == "damage":
    mode = sys.argv[3]
    clip_path = sys.argv[4]
    def read_roots(path):
        con = sqlite3.connect(path)
        try:
            ps = con.execute("PRAGMA page_size;").fetchone()[0]
            roots = dict(con.execute("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;").fetchall())
        finally:
            con.close()
        return int(ps), roots
    def wipe_page(path, pno, ps):
        with open(path, "r+b") as f:
            f.seek((pno - 1) * ps)
            f.write(b"\xff" * ps)
    if mode == "bookmarks":
        trigger_path = sys.argv[5]
        con = sqlite3.connect(db_path)
        try:
            con.execute("INSERT OR IGNORE INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (99, ?, 'Trigger', 1000, '2026-12-22T10:00:00.0000000Z', '');", (trigger_path,))
            con.commit()
        finally:
            con.close()
        checkpoint(db_path)
    if mode in ("file_list", "bookmarks", "both", "all_tables"):
        ps, roots = read_roots(db_path)
        if mode in ("file_list", "both", "all_tables"):
            wipe_page(db_path, roots["MediaFiles"], ps)
        if mode in ("bookmarks", "both", "all_tables"):
            wipe_page(db_path, roots["Bookmarks"], ps)
        if mode == "all_tables":
            wipe_page(db_path, roots["PlaybackPositions"], ps)
    elif mode == "truncated":
        ps, _ = read_roots(db_path)
        with open(db_path, "rb") as f:
            raw = f.read()
        with open(db_path, "wb") as f:
            f.write(raw[:len(raw) - ps * 2])
    elif mode == "header":
        with open(db_path, "r+b") as f:
            f.seek(0)
            f.write(b"CORRUPT_HEADER!!")
    elif mode == "wal":
        import os, shutil, tempfile
        stage_dir = tempfile.mkdtemp(prefix="mp-wal-stage-")
        try:
            stage_db = os.path.join(stage_dir, "stage.db")
            shutil.copy2(db_path, stage_db)
            con = sqlite3.connect(stage_db)
            try:
                con.execute("PRAGMA journal_mode=WAL;")
                con.execute("PRAGMA wal_autocheckpoint=0;")
                con.execute("INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (3, ?, ?, ?, ?, ?);",
                            (clip_path, "WAL Mark", 9999, "2026-12-22T10:15:00.0000000Z", "v2:100:aaaa"))
                con.execute("UPDATE PlaybackPositions SET PositionMs = 22222 WHERE FilePath = ?;", (clip_path,))
                con.execute("UPDATE WatchHistory SET LastPlayedUtc = '2026-12-22T10:15:00.0000000Z' WHERE FilePath = ?;", (clip_path,))
                con.execute("UPDATE MediaTrackPreferences SET AudioTrackId = 3, AudioTrackIndex = 2, AudioTrackName = 'Japanese', AudioDelayMs = -350, SubtitleDelayMs = 450 WHERE FilePath = ?;", (clip_path,))
                con.commit()
                # Snapshot base DB and live -wal while connection stays open so close-time checkpoint cannot erase WAL frames.
                shutil.copy2(stage_db, db_path)
                shutil.copy2(stage_db + "-wal", db_path + "-wal")
            finally:
                con.close()
            stale_shm = db_path + "-shm"
            if os.path.exists(stale_shm):
                os.remove(stale_shm)
            wal_path = db_path + "-wal"
            if not os.path.exists(wal_path) or os.path.getsize(wal_path) <= 32:
                raise AssertionError("Expected live uncheckpointed WAL file (>32 bytes) before header corruption.")
            probe_db = os.path.join(stage_dir, "probe_no_wal.db")
            shutil.copy2(db_path, probe_db)
            pcon = sqlite3.connect(probe_db)
            try:
                base_bm = pcon.execute("SELECT COUNT(*) FROM Bookmarks;").fetchone()[0]
                wal_bm = pcon.execute("SELECT COUNT(*) FROM Bookmarks WHERE Name = 'WAL Mark';").fetchone()[0]
                base_pos = pcon.execute("SELECT PositionMs FROM PlaybackPositions WHERE FilePath = ?;", (clip_path,)).fetchone()[0]
                base_tp = pcon.execute("SELECT AudioTrackName, AudioDelayMs FROM MediaTrackPreferences WHERE FilePath = ?;", (clip_path,)).fetchone()
            finally:
                pcon.close()
            if base_bm != 2 or wal_bm != 0 or base_pos != 12345 or base_tp != ("French", -150):
                raise AssertionError(f"Expected WAL changes only in -wal, got base_bm={base_bm}, wal_bm={wal_bm}, base_pos={base_pos}, base_tp={base_tp}")
        finally:
            shutil.rmtree(stage_dir, ignore_errors=True)
        with open(db_path, "r+b") as f:
            f.seek(0)
            f.write(b"CORRUPT_WAL_HDR!")
    else:
        raise ValueError(f"Unknown mode: {mode}")
'@

        foreach ($label in @('fresh', 'v1.10.0', 'v1.13.0')) {
            $dbFile = Join-Path $workRoot "snapshot-$label.db"
            $p1 = ($seedAndDamagePy | & python - seed $dbFile $chapterVideo).Trim()
            if ($LASTEXITCODE -ne 0) { throw "Failed to seed damage baseline $label (exit $LASTEXITCODE)." }
            Write-UpgLog "[DAMAGE] Seeded $label (page1_type=$p1)"
            if ($label -in @('v1.10.0', 'v1.13.0') -and $p1 -ne '0x05') {
                throw "Expected real upgraded $label playlist.db to have 2-page sqlite_master (0x05), got $p1."
            }
        }

        $triggerVideo = Join-Path $mediaDir 'damage_trigger.mp4'
        Copy-Item -LiteralPath $chapterVideo -Destination $triggerVideo -Force

        $damageModes = @('file_list', 'bookmarks', 'both', 'all_tables', 'truncated', 'header', 'wal')
        foreach ($mode in $damageModes) {
            $results = @{}
            foreach ($label in @('fresh', 'v1.10.0', 'v1.13.0')) {
                $caseDir = Join-Path $workRoot "dmg-$mode-$label"
                New-Item -ItemType Directory -Force -Path $caseDir | Out-Null
                # Keep settings neutral so resume does not overwrite positions before quarantine inspection.
                $neutralSettings = '{"SettingsVersion":"11","ResumePlayback":false}'
                [System.IO.File]::WriteAllText((Join-Path $caseDir 'settings.json'), $neutralSettings, $utf8NoBom)
                $caseDb = Join-Path $caseDir 'playlist.db'
                Copy-Item -LiteralPath (Join-Path $workRoot "snapshot-$label.db") -Destination $caseDb -Force
                $seedAndDamagePy | & python - damage $caseDb $mode $chapterVideo $triggerVideo
                if ($LASTEXITCODE -ne 0) { throw "Failed to inflict damage mode=$mode on $label (exit $LASTEXITCODE)." }

                [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $caseDir, 'Process')
                # Use a separate trigger clip for bookmarks-only damage so closing the window does not
                # overwrite the recovered resume position row for $chapterVideo.
                $launchArgs = if ($mode -eq 'bookmarks') { "`"$triggerVideo`"" } else { $null }
                $pDmg = if ($launchArgs) {
                    Start-Process -FilePath $resolvedNewExe -ArgumentList $launchArgs -PassThru
                } else {
                    Start-Process -FilePath $resolvedNewExe -PassThru
                }
                $spawnedProcs.Add($pDmg)
                [void](Wait-AppReady -Proc $pDmg -ProfileDir $caseDir -MinReadyCount 1 -TimeoutSeconds 60)

                $qDl = [DateTime]::UtcNow.AddSeconds(15)
                $qFound = $false
                while ([DateTime]::UtcNow -lt $qDl) {
                    if ((Get-ChildItem -LiteralPath $caseDir -Filter 'playlist.db*.corrupt.*' -ErrorAction SilentlyContinue).Count -gt 0) {
                        $qFound = $true; break
                    }
                    Start-Sleep -Milliseconds 150
                }
                if (-not $qFound) {
                    throw "[DAMAGE] Mode=$mode Baseline=$label did not quarantine playlist.db within 15s."
                }
                Start-Sleep -Milliseconds 300
                Close-AppCleanly -Proc $pDmg -Label "dmg-$mode-$label"

                $state = Read-PlaylistDbState -DbPath $caseDb
                # Assert exact non-vacuous expected counts for each damage mode.
                $bmCount = @($state.bookmarks).Count
                $posList = @($state.positions | ForEach-Object { [int64]$_ })
                $tpList = @($state.track_prefs)
                switch ($mode) {
                    { $_ -in @('file_list', 'truncated', 'header') } {
                        if ($bmCount -ne 2 -or ($posList -notcontains 12345L) -or $tpList.Count -ne 1 -or
                            $tpList[0].audio_name -ne 'French' -or [int]$tpList[0].audio_delay -ne -150 -or
                            [int]$tpList[0].sub_delay -ne 250 -or $tpList[0].ext_sub -ne 'C:\subs\clip.srt') {
                            throw "[DAMAGE] Mode=$mode Baseline=$label unexpected state: bm=$bmCount pos=$($posList -join ',') tp=$($tpList | ConvertTo-Json -Compress)"
                        }
                    }
                    'wal' {
                        if ($bmCount -ne 3 -or ($posList -notcontains 22222L) -or $tpList.Count -ne 1 -or
                            $tpList[0].audio_name -ne 'Japanese' -or [int]$tpList[0].audio_delay -ne -350 -or
                            [int]$tpList[0].sub_delay -ne 450 -or $tpList[0].ext_sub -ne 'C:\subs\clip.srt') {
                            throw "[DAMAGE] Mode=$mode Baseline=$label unexpected state: bm=$bmCount pos=$($posList -join ',') tp=$($tpList | ConvertTo-Json -Compress)"
                        }
                    }
                    { $_ -in @('bookmarks', 'both') } {
                        if ($bmCount -ne 0 -or ($posList -notcontains 12345L) -or $tpList.Count -ne 1 -or
                            $tpList[0].audio_name -ne 'French' -or [int]$tpList[0].audio_delay -ne -150 -or
                            [int]$tpList[0].sub_delay -ne 250 -or $tpList[0].ext_sub -ne 'C:\subs\clip.srt') {
                            throw "[DAMAGE] Mode=$mode Baseline=$label unexpected state: bm=$bmCount pos=$($posList -join ',') tp=$($tpList | ConvertTo-Json -Compress)"
                        }
                    }
                    'all_tables' {
                        if ($bmCount -ne 0 -or $posList.Count -ne 0 -or $tpList.Count -ne 1 -or
                            $tpList[0].audio_name -ne 'French' -or [int]$tpList[0].audio_delay -ne -150 -or
                            [int]$tpList[0].sub_delay -ne 250 -or $tpList[0].ext_sub -ne 'C:\subs\clip.srt') {
                            throw "[DAMAGE] Mode=$mode Baseline=$label unexpected state: bm=$bmCount pos=$($posList -join ',') tp=$($tpList | ConvertTo-Json -Compress)"
                        }
                    }
                }
                $seenRow = @($state.seen | Where-Object { $_.file_path -eq $chapterVideo })
                $seenDay = if ($mode -eq 'wal') { '2026-12-22T10:15:00.0000000Z' } else { '2026-12-22T10:10:00.0000000Z' }
                if ($seenRow.Count -ne 1 -or $seenRow[0].seen -ne 1 -or $seenRow[0].fp -ne 'v2:100:aaaa' -or
                    ([datetime]$seenRow[0].last_played).ToUniversalTime() -ne ([datetime]$seenDay).ToUniversalTime()) {
                    throw "[DAMAGE] Mode=$mode Baseline=$label lost what was seen: $($state.seen | ConvertTo-Json -Compress)"
                }
                # The trigger clip was played just now, so its row differs from run to run.
                $state.seen = $seenRow
                $results[$label] = ($state | ConvertTo-Json -Compress -Depth 6)
            }

            if ($results['v1.10.0'] -ne $results['fresh']) {
                throw "[DAMAGE] Mode=$mode mismatch v1.10.0 vs fresh:`n  fresh=$($results['fresh'])`n  v1.10.0=$($results['v1.10.0'])"
            }
            if ($results['v1.13.0'] -ne $results['fresh']) {
                throw "[DAMAGE] Mode=$mode mismatch v1.13.0 vs fresh:`n  fresh=$($results['fresh'])`n  v1.13.0=$($results['v1.13.0'])"
            }
            Write-UpgLog "[DAMAGE] MODE=$mode PASS (v1.10.0 == v1.13.0 == fresh)"
        }
        Write-UpgLog "UPGRADED_DB_DAMAGE_OK=True MODES=7 BASELINES=v1.10.0,v1.13.0 TRACK_PREFS_RECOVERY_OK=True SEEN_RECOVERY_OK=True"
    }
    elseif ($DamageMatrixOnly) {
        throw "DamageMatrixOnly requires both v1.10.0 and v1.13.0 baselines."
    }

    # Phase D: What was seen, back to v1.20.0 and forward again.
    if (-not $DamageMatrixOnly) {
        Write-UpgLog '=== What was seen: new build -> v1.20.0 -> new build ==='
        $seenDir = Join-Path $workRoot 'seen'
        $seenProfile = Join-Path $seenDir 'profile'
        $seenDl = Join-Path $seenDir 'dl'
        New-Item -ItemType Directory -Force -Path $seenProfile, $seenDl | Out-Null
        $seenExes = @{}
        foreach ($ver in '1.20.0', '1.21.0') {
            $dl = Join-Path $seenDl $ver
            New-Item -ItemType Directory -Force -Path $dl | Out-Null
            & gh release download "v$ver" --repo $Repository --pattern "MediaPlayer-$ver-win-x64.zip" --pattern 'SHA256SUMS.txt' --dir $dl
            if ($LASTEXITCODE -ne 0) { throw "gh release download v$ver failed (exit $LASTEXITCODE)." }
            $seenZip = Join-Path $dl "MediaPlayer-$ver-win-x64.zip"
            & pwsh -NoProfile -File $checksumScript -ZipPath $seenZip -ChecksumsPath (Join-Path $dl 'SHA256SUMS.txt')
            if ($LASTEXITCODE -ne 0) { throw "Checksum verification failed for v$ver (exit $LASTEXITCODE)." }
            Expand-Archive -LiteralPath $seenZip -DestinationPath (Join-Path $dl 'exe') -Force
            $seenExes[$ver] = Join-Path $dl 'exe\MediaPlayer.exe'
        }
        $clips = @{}
        foreach ($clip in @(@('seen', 7), @('half', 40), @('later', 40), @('new', 10), @('extra', 10))) {
            $clips[$clip[0]] = Join-Path $seenDir "$($clip[0]).mp4"
            & ffmpeg -y -loglevel error -f lavfi -i "testsrc=size=320x240:rate=5:duration=$($clip[1])" -c:v libx264 -pix_fmt yuv420p -g 5 $clips[$clip[0]]
            if ($LASTEXITCODE -ne 0) { throw "ffmpeg could not make $($clip[0]).mp4 (exit $LASTEXITCODE)." }
        }
        $seenStates = {
            param($MainEl)
            $isRow = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
            $states = [ordered]@{}
            foreach ($row in (Find-NamedControl -MainEl $MainEl -Name 'Playlist').FindAll([System.Windows.Automation.TreeScope]::Descendants, $isRow)) {
                $cells = @($row.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
                $states[[regex]::Match($cells[0], 'seen|half|later|new|extra').Value] = [string]($cells | Where-Object { $_ -match '^(New|Seen|Half seen, \d+%)$' } | Select-Object -First 1)
            }
            return $states
        }
        $runSeen = {
            param([string]$Exe, [string[]]$Files, [scriptblock]$Until, [string]$Label, [scriptblock]$Act)
            [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $seenProfile, 'Process')
            $startArgs = @{ FilePath = $Exe; PassThru = $true }
            if ($Files) { $startArgs.ArgumentList = @($Files | ForEach-Object { "`"$_`"" }) }
            $proc = Start-Process @startArgs
            $spawnedProcs.Add($proc)
            $script:startedSeen++
            $hwnd = Wait-AppReady -Proc $proc -ProfileDir $seenProfile -MinReadyCount $script:startedSeen -TimeoutSeconds 60
            $main = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
            if ($Act) {
                # Windows lets a program take the front only after an input of its own. No program uses F24.
                [UpgradeUiaHelper]::SendKey(0x87)
                [void][UpgradeUiaHelper]::SetForegroundWindow($hwnd)
                & $Act $main
            }
            $deadline = [DateTime]::UtcNow.AddSeconds(60)
            while (-not (& $Until $main)) {
                if ([DateTime]::UtcNow -gt $deadline) { throw "[$Label] It did not come to that within 60 s. $((& $seenStates $main) | ConvertTo-Json -Compress) $((Get-ElapsedAndDuration -MainEl $main).Raw)" }
                Start-Sleep -Milliseconds 300
            }
            $states = & $seenStates $main
            Close-AppCleanly -Proc $proc -Label $Label
            $db = Read-PlaylistDbState -DbPath (Join-Path $seenProfile 'playlist.db')
            if ([int]$db.user_version -ne 11) { throw "[$Label] user_version=$($db.user_version)." }
            if (Get-ChildItem -LiteralPath $seenProfile -Filter '*.corrupt.*') { throw "[$Label] The database was taken for a damaged one." }
            Write-UpgLog "[SEEN] $Label $($states | ConvertTo-Json -Compress) rows=$($db.seen.Count) places=$($db.positions -join ',')"
            return $states
        }
        $script:startedSeen = 0
        $isPlayedTo = { param($Main, $Seconds, $Length) $at = Get-ElapsedAndDuration -MainEl $Main; $at.Duration -eq $Length -and $at.Elapsed -ge $Seconds }
        [void](& $runSeen $resolvedNewExe @($clips.seen) { param($m) (& $seenStates $m)['seen'] -eq 'Seen' } 'new build, to the end')
        [void](& $runSeen $resolvedNewExe @($clips.half) { param($m) & $isPlayedTo $m 12 40 } 'new build, half')
        [void](& $runSeen $seenExes['1.20.0'] @($clips.later, $clips.new) { param($m) & $isPlayedTo $m 12 40 } 'v1.20.0')
        $last = & $runSeen $resolvedNewExe @() { param($m) (& $seenStates $m).Count -eq 4 } 'new build again'
        if ($last['seen'] -ne 'Seen' -or $last['half'] -notmatch '^Half seen, (2[89]|3\d|4\d)%$' -or $last['later'] -notmatch '^Half seen, (2[89]|3\d|4\d)%$' -or $last['new'] -ne 'New') {
            throw "[SEEN] The states did not survive v1.20.0: $($last | ConvertTo-Json -Compress)"
        }
        Write-UpgLog 'SEEN_THERE_AND_BACK_OK=True BASELINE=v1.20.0'

        # The own order of the list: v1.21.0 adds a video, plays it, and takes another one out.
        $orderOf = { param($Main) (& $seenStates $Main).Keys -join ',' }
        $focusRow = {
            param($Main, [string]$Name)
            $isRow = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
            $list = Find-NamedControl -MainEl $Main -Name 'Playlist'
            $row = $list.FindAll([System.Windows.Automation.TreeScope]::Descendants, $isRow) | Where-Object { $_.Current.Name -match $Name } | Select-Object -First 1
            $list.SetFocus()
            $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
        }
        $waitOrder = {
            param($Main, [string]$Expected)
            $until = [DateTime]::UtcNow.AddSeconds(8)
            while ((& $orderOf $Main) -ne $Expected) {
                if ([DateTime]::UtcNow -gt $until) { throw "[ORDER] The list is $(& $orderOf $Main) and not $Expected." }
                Start-Sleep -Milliseconds 100
            }
        }
        [void](& $runSeen $resolvedNewExe @() { param($m) (& $orderOf $m) -eq 'half,later,seen,new' } 'new build, two moves' {
            param($m)
            & $waitOrder $m 'seen,half,later,new'
            & $focusRow $m 'seen'
            [UpgradeUiaHelper]::SendAltKey(0x28) # Alt+Down
            & $waitOrder $m 'half,seen,later,new'
            [UpgradeUiaHelper]::SendAltKey(0x28)
        })
        [void](& $runSeen $seenExes['1.21.0'] @($clips.extra) { param($m) $states = & $seenStates $m; $states.Count -eq 4 -and $states.Contains('extra') -and -not $states.Contains('later') -and (& $isPlayedTo $m 2 10) } 'v1.21.0' {
            param($m)
            $until = [DateTime]::UtcNow.AddSeconds(20)
            while (-not (& $seenStates $m).Contains('extra') -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 100 }
            # While the program still reads the new file, it makes the rows again, and the selection can get lost.
            foreach ($try in 1..5) {
                & $focusRow $m 'later'
                [UpgradeUiaHelper]::SendKey(0x2E) # Delete
                Start-Sleep -Milliseconds 1500
                if (-not (& $seenStates $m).Contains('later')) { break }
            }
        })
        $last = & $runSeen $resolvedNewExe @() { param($m) (& $seenStates $m).Count -eq 4 } 'new build again'
        if (($last.Keys -join ',') -ne 'half,seen,new,extra') { throw "[ORDER] The order did not survive v1.21.0: $($last.Keys -join ',')" }
        Write-UpgLog 'OWN_ORDER_THERE_AND_BACK_OK=True BASELINE=v1.21.0'
    }

    if (-not $DamageMatrixOnly -and -not $WatchHistoryOnly) {
        Write-UpgLog "UPGRADE_COMPAT_ALL_PASSED=True"
    }
}
finally {
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $prevDataDir, 'Process')
    foreach ($p in $spawnedProcs) {
        try { if ($p -and -not $p.HasExited) { $p.Kill() } } catch { }
        try { $p.Dispose() } catch { }
    }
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
