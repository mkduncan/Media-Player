<#
.SYNOPSIS
    Runs a three-session clean-profile Windows UI Automation verification against a built MediaPlayer.exe
    (normal clean first run, consent/SFace/DPAPI/clear, and a forced high-contrast session).
    Uses isolated temporary profile directories and a short synthetic clip generated from a repository portrait;
    never reads or modifies %LocalAppData%\MediaPlayer.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,

    [string]$PortraitSourcePath = '',

    [string]$CropFilter = 'crop=640:360:690:185,format=yuv420p',

    [string]$LogFile = ''
)

$ErrorActionPreference = 'Stop'

# UIAutomationClient/Types are Desktop (.NET Framework / PowerShell 5.1) assemblies.
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $ps51 = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $fwdArgs = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', $PSCommandPath,
        '-ExePath', $ExePath,
        '-CropFilter', $CropFilter
    )
    if (-not [string]::IsNullOrWhiteSpace($PortraitSourcePath)) {
        $fwdArgs += @('-PortraitSourcePath', $PortraitSourcePath)
    }
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        $fwdArgs += @('-LogFile', $LogFile)
    }
    & $ps51 @fwdArgs
    exit $LASTEXITCODE
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type -ReferencedAssemblies @('UIAutomationClient', 'UIAutomationTypes') -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;

public static class UiaWin32Helper
{
    public static Task InvokeElementAsync(InvokePattern pattern)
    {
        return Task.Run(() =>
        {
            pattern.Invoke();
        });
    }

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
    public static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;

    private static INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        var input = new INPUT
        {
            type = INPUT_KEYBOARD
        };
        input.u.ki = new KEYBDINPUT
        {
            wVk = vk,
            wScan = 0,
            dwFlags = keyUp ? KEYEVENTF_KEYUP : 0u,
            time = 0,
            dwExtraInfo = IntPtr.Zero
        };
        return input;
    }

    public static void SendKey(ushort vk)
    {
        var inputs = new[] { MakeKeyInput(vk, false), MakeKeyInput(vk, true) };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != inputs.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for key " + vk);
        }
    }

    public static void SendCtrlKey(ushort vk)
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_CONTROL, false),
            MakeKeyInput(vk, false),
            MakeKeyInput(vk, true),
            MakeKeyInput(VK_CONTROL, true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != inputs.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for Ctrl+" + vk);
        }
    }

    public const uint WM_CLOSE = 0x0010;
    public const uint WM_COMMAND = 0x0111;
    public const uint BM_CLICK = 0x00F5;
    public const int IDYES = 6;
    public const int IDNO = 7;

    public sealed class WindowInfo
    {
        public IntPtr Hwnd;
        public string ClassName;
        public string Title;
    }

    public static List<WindowInfo> GetVisibleWindowsForProcess(int pid)
    {
        var list = new List<WindowInfo>();
        EnumWindows((hWnd, _) =>
        {
            uint winPid;
            GetWindowThreadProcessId(hWnd, out winPid);
            if (winPid != (uint)pid || !IsWindowVisible(hWnd)) return true;

            var cls = new StringBuilder(256);
            GetClassName(hWnd, cls, cls.Capacity);
            var title = new StringBuilder(512);
            GetWindowText(hWnd, title, title.Capacity);
            list.Add(new WindowInfo
            {
                Hwnd = hWnd,
                ClassName = cls.ToString(),
                Title = title.ToString()
            });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static IntPtr FindMainWindow(int pid)
    {
        foreach (var w in GetVisibleWindowsForProcess(pid))
        {
            if (w.ClassName != "#32770" && !string.IsNullOrEmpty(w.Title))
            {
                return w.Hwnd;
            }
        }
        return IntPtr.Zero;
    }

    public static IntPtr FindDialog(int pid, string titleContains)
    {
        foreach (var w in GetVisibleWindowsForProcess(pid))
        {
            if (w.ClassName == "#32770" &&
                (string.IsNullOrEmpty(titleContains) ||
                 w.Title.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return w.Hwnd;
            }
        }
        return IntPtr.Zero;
    }
}
"@

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
if ([string]::IsNullOrWhiteSpace($PortraitSourcePath)) {
    $PortraitSourcePath = Join-Path $repoRoot 'docs\images\face-subjects.png'
}

$resolvedExe = (Resolve-Path $ExePath).Path
if (-not (Test-Path $resolvedExe)) {
    throw "Executable not found: $ExePath"
}
if (-not (Test-Path $PortraitSourcePath)) {
    throw "Portrait source image not found: $PortraitSourcePath"
}

$ffmpegCmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
if (-not $ffmpegCmd) {
    throw "ffmpeg.exe was not found on PATH; cannot generate synthetic UIA test video."
}
$pythonCmd = Get-Command python -ErrorAction SilentlyContinue
if (-not $pythonCmd) {
    throw "python.exe was not found on PATH; cannot inspect SQLite playlist.db."
}

$logLines = New-Object System.Collections.Generic.List[string]
function Write-UiaLog([string]$Message) {
    $ts = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss.fff')
    $line = "$ts [UIA] $Message"
    Write-Host $line
    $script:logLines.Add($line)
}

function Invoke-SqliteQueryJson([string]$DbPath, [string]$PythonCode) {
    $env:UIA_DB_PATH = $DbPath
    try {
        $out = & $pythonCmd.Source -c $PythonCode 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "SQLite inspection failed for '$DbPath': $out"
        }
        return ($out -join "`n").Trim()
    }
    finally {
        Remove-Item Env:UIA_DB_PATH -ErrorAction SilentlyContinue
    }
}

function Wait-UntilReady([System.Diagnostics.Process]$Proc, [string]$ProfileDir, [int]$TimeoutSeconds = 60) {
    $logPath = Join-Path $ProfileDir 'Logs\app.log'
    $dbPath = Join-Path $ProfileDir 'playlist.db'
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)

    while ([DateTime]::UtcNow -lt $deadline) {
        if ($Proc.HasExited) {
            throw "MediaPlayer.exe exited prematurely with code $($Proc.ExitCode) before reaching MainForm ready."
        }
        $hwnd = [UiaWin32Helper]::FindMainWindow($Proc.Id)
        $hasDb = Test-Path $dbPath
        $ready = $false
        if (Test-Path $logPath) {
            try {
                $fs = [System.IO.File]::Open($logPath, 'Open', 'Read', 'ReadWrite')
                try {
                    $sr = New-Object System.IO.StreamReader($fs)
                    $txt = $sr.ReadToEnd()
                    $ready = $txt.Contains('MainForm ready')
                }
                finally {
                    $fs.Dispose()
                }
            }
            catch { }
        }
        if ($hwnd -ne [IntPtr]::Zero -and $hasDb -and $ready) {
            $Proc.WaitForInputIdle(3000) | Out-Null
            return $hwnd
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Timed out waiting ${TimeoutSeconds}s for MediaPlayer.exe ($($Proc.Id)) to reach MainForm ready with visible HWND and playlist.db."
}

function Get-MainAutomationElement([IntPtr]$Hwnd, [int]$ProcessId) {
    if (-not [Environment]::UserInteractive) {
        throw "UIA_DESKTOP_UNAVAILABLE: Process is not running in an interactive desktop session (UserInteractive=False)."
    }
    try {
        $el = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
        if (-not $el) {
            throw "AutomationElement.FromHandle returned null for HWND $Hwnd."
        }
        $all = $el.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition)
        if ($all.Count -eq 0) {
            throw "UI Automation returned 0 descendant controls for PID $ProcessId HWND $Hwnd."
        }
        return $el
    }
    catch {
        throw "UIA_DESKTOP_UNAVAILABLE: Failed to attach Windows UI Automation to PID $ProcessId (UserInteractive=$([Environment]::UserInteractive), HWND=$Hwnd): $($_.Exception.Message)"
    }
}

function Find-TopMenuItem([System.Windows.Automation.AutomationElement]$MainEl, [string]$TopMenuName) {
    $menuBarCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuBar)
    $menuBar = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $menuBarCond)
    $searchRoot = if ($menuBar) { $menuBar } else { $MainEl }
    $scope = if ($menuBar) { [System.Windows.Automation.TreeScope]::Children } else { [System.Windows.Automation.TreeScope]::Descendants }
    $itemCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuItem)
    foreach ($item in $searchRoot.FindAll($scope, $itemCond)) {
        if ([string]$item.Current.Name -eq $TopMenuName) {
            return $item
        }
    }
    return $null
}

function Find-MenuItemInProcess([System.Windows.Automation.AutomationElement]$MainEl, [System.Windows.Automation.AutomationElement]$TopMenuItem, [IntPtr]$MainHwnd, [int]$ProcessId, [string]$TargetName) {
    $normTarget = $TargetName.TrimEnd('.').Trim()
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuItem)

    $roots = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
    foreach ($win in [UiaWin32Helper]::GetVisibleWindowsForProcess($ProcessId)) {
        # Skip main window & dialogs here: dropdown ToolStrip menus appear as separate popup HWNDs.
        if ($win.Hwnd -ne [IntPtr]::Zero -and $win.Hwnd -ne $MainHwnd -and $win.ClassName -ne '#32770') {
            try {
                $winEl = [System.Windows.Automation.AutomationElement]::FromHandle($win.Hwnd)
                if ($winEl) { $roots.Add($winEl) }
            }
            catch { }
        }
    }
    if ($TopMenuItem) { $roots.Add($TopMenuItem) }

    foreach ($root in $roots) {
        try {
            $matches = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
            foreach ($item in $matches) {
                $name = [string]$item.Current.Name
                $normName = $name.TrimEnd('.').Trim()
                if ($name -eq $TargetName -or $normName -eq $normTarget) {
                    return $item
                }
            }
        }
        catch { }
    }
    return $null
}

function Start-MenuClickAsync([System.Windows.Automation.AutomationElement]$MainEl, [IntPtr]$MainHwnd, [int]$ProcessId, [string]$TopMenu, [string]$SubMenu) {
    $topItem = Find-TopMenuItem -MainEl $MainEl -TopMenuName $TopMenu
    if (-not $topItem) {
        throw "Top menu item '$TopMenu' not found in UIA tree for PID $ProcessId."
    }

    $expanded = $false
    $expandPat = $null
    if ($topItem.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expandPat)) {
        $expandPat.Expand()
        $expanded = $true
    }
    else {
        $invPat = $null
        if ($topItem.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invPat)) {
            $invPat.Invoke()
            $expanded = $true
        }
    }
    if (-not $expanded) {
        throw "Could not expand top menu '$TopMenu'."
    }

    $subItem = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline) {
        $subItem = Find-MenuItemInProcess -MainEl $MainEl -TopMenuItem $topItem -MainHwnd $MainHwnd -ProcessId $ProcessId -TargetName $SubMenu
        if ($subItem) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $subItem) {
        throw "Submenu item '$SubMenu' under '$TopMenu' not found in UIA tree for PID $ProcessId."
    }

    $subInv = $null
    if (-not $subItem.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$subInv)) {
        throw "Submenu item '$SubMenu' does not support InvokePattern."
    }

    # Invoke via compiled C# Task.Run so modal MessageBox dialogs do not deadlock UIA and avoid PS runspace affinity.
    return [UiaWin32Helper]::InvokeElementAsync([System.Windows.Automation.InvokePattern]$subInv)
}

function Confirm-ModalDialog([int]$ProcessId, [string]$TitleContains, [int]$ButtonId, [string]$ButtonText, [int]$TimeoutSeconds = 15) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $dlgHwnd = [UiaWin32Helper]::FindDialog($ProcessId, $TitleContains)
        if ($dlgHwnd -ne [IntPtr]::Zero) {
            Start-Sleep -Milliseconds 100
            $btnHwnd = [UiaWin32Helper]::GetDlgItem($dlgHwnd, $ButtonId)
            # Never call UIA FromHandle on #32770 while subInv.Invoke() is blocked inside MessageBox; post Win32 WM_COMMAND.
            [UiaWin32Helper]::PostMessage($dlgHwnd, [UiaWin32Helper]::WM_COMMAND, [IntPtr]$ButtonId, $btnHwnd) | Out-Null

            $closeDeadline = [DateTime]::UtcNow.AddSeconds(5)
            $reposted = $false
            while ([DateTime]::UtcNow -lt $closeDeadline) {
                $stillOpen = [UiaWin32Helper]::FindDialog($ProcessId, $TitleContains)
                if ($stillOpen -eq [IntPtr]::Zero) {
                    return
                }
                if (-not $reposted -and ($closeDeadline - [DateTime]::UtcNow).TotalSeconds -lt 4.0) {
                    $btnHwnd = [UiaWin32Helper]::GetDlgItem($stillOpen, $ButtonId)
                    [UiaWin32Helper]::PostMessage($stillOpen, [UiaWin32Helper]::WM_COMMAND, [IntPtr]$ButtonId, $btnHwnd) | Out-Null
                    $reposted = $true
                }
                Start-Sleep -Milliseconds 100
            }
            throw "Modal dialog '$TitleContains' remained open after posting WM_COMMAND for button '$ButtonText' ($ButtonId)."
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting ${TimeoutSeconds}s for modal dialog '$TitleContains' with button '$ButtonText'."
}

function Close-Cleanly([System.Diagnostics.Process]$Proc, [IntPtr]$Hwnd) {
    if (-not $Proc.HasExited) {
        [UiaWin32Helper]::PostMessage($Hwnd, [UiaWin32Helper]::WM_CLOSE, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        if (-not $Proc.WaitForExit(20000)) {
            $Proc.Kill()
            throw "MediaPlayer.exe did not exit within 20 seconds after WM_CLOSE."
        }
    }
    if ($Proc.ExitCode -ne 0) {
        throw "MediaPlayer.exe exited with non-zero code $($Proc.ExitCode)."
    }
}

function Test-FocusInSubtree {
    param(
        [System.Windows.Automation.AutomationElement]$Target,
        [System.Windows.Automation.TreeWalker]$ControlWalker,
        [int]$ProcessId,
        [string]$ExpectedName
    )
    $focused = $null
    try {
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    }
    catch {
        return $null
    }
    if (-not $focused) { return $null }
    try {
        if ($focused.Current.ProcessId -ne $ProcessId) { return $null }
        if (-not [string]::IsNullOrWhiteSpace($ExpectedName) -and $focused.Current.Name -eq $ExpectedName) {
            return $focused
        }
    }
    catch {
        return $null
    }
    $cursor = $focused
    for ($depth = 0; $depth -lt 4 -and $cursor; $depth++) {
        try {
            if ([System.Windows.Automation.Automation]::Compare($cursor, $Target)) {
                return $focused
            }
            $cursor = $ControlWalker.GetParent($cursor)
        }
        catch {
            break
        }
    }
    return $null
}

$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("mp_uia_" + [Guid]::NewGuid().ToString('N'))
$s1Profile = Join-Path $workRoot 's1_profile'
$s2Profile = Join-Path $workRoot 's2_profile'
$s3Profile = Join-Path $workRoot 's3_profile'
$sampleDir = Join-Path $workRoot 'sample'
$sampleVideo = Join-Path $sampleDir 'uia_studio_sample.mp4'
$spawnedProcs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]

New-Item -ItemType Directory -Force -Path $s1Profile, $s2Profile, $s3Profile, $sampleDir | Out-Null

$prevDataDir = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', 'Process')
$prevForceHc = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', 'Process')
try {
    Write-UiaLog "Generating 4s H.264 synthetic sample video from $PortraitSourcePath..."
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -loop 1 -i $PortraitSourcePath -vf $CropFilter -t 4 -r 10 -c:v libx264 -pix_fmt yuv420p $sampleVideo
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $sampleVideo)) {
        throw "ffmpeg failed to generate sample video at $sampleVideo."
    }

    # ================================================================
    # Session 1: First run, schema/settings v4, consent false, 0 downloads, UIA audit
    # ================================================================
    Write-UiaLog "Starting Session 1 (clean first run) with MEDIAPLAYER_DATA_DIR=$s1Profile"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s1Profile, 'Process')
    $p1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p1)

    $hwnd1 = Wait-UntilReady -Proc $p1 -ProfileDir $s1Profile -TimeoutSeconds 60
    $main1 = Get-MainAutomationElement -Hwnd $hwnd1 -ProcessId $p1.Id

    $interactiveTypes = @(
        [System.Windows.Automation.ControlType]::Button,
        [System.Windows.Automation.ControlType]::Edit,
        [System.Windows.Automation.ControlType]::ComboBox,
        [System.Windows.Automation.ControlType]::Slider,
        [System.Windows.Automation.ControlType]::List,
        [System.Windows.Automation.ControlType]::DataGrid,
        [System.Windows.Automation.ControlType]::Table,
        [System.Windows.Automation.ControlType]::MenuBar,
        [System.Windows.Automation.ControlType]::MenuItem
    )

    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $all1 = $main1.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $checked = 0
    $unnamedList = New-Object System.Collections.Generic.List[string]
    $seekSliderFound = $false
    $seekPatterns = ''
    $playEl = $null

    foreach ($el in $all1) {
        $ct = $el.Current.ControlType
        if ($interactiveTypes -notcontains $ct) { continue }
        # Skip internal scrollbar arrow/thumb buttons nested directly inside a ScrollBar.
        $parent = $null
        try { $parent = $walker.GetParent($el) } catch { }
        if ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar) {
            continue
        }
        $checked++
        $name = [string]$el.Current.Name
        if ([string]::IsNullOrWhiteSpace($name)) {
            $unnamedList.Add("$($ct.ProgrammaticName) (AutomationId=$($el.Current.AutomationId), Class=$($el.Current.ClassName))")
        }
        if ($name -eq 'Play' -and $ct -eq [System.Windows.Automation.ControlType]::Button) {
            $playEl = $el
        }
        if ($name -eq 'Seek') {
            if ($ct -ne [System.Windows.Automation.ControlType]::Slider) {
                throw "Seek control has ControlType $($ct.ProgrammaticName), expected ControlType.Slider."
            }
            $pats = $el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }
            $seekPatterns = $pats -join ','
            $hasVal = $el.GetSupportedPatterns() | Where-Object { $_.Id -eq [System.Windows.Automation.ValuePattern]::Pattern.Id }
            if (-not $hasVal) {
                throw "Seek Slider does not expose ValuePattern (supported: $seekPatterns)."
            }
            $seekSliderFound = $true
        }
    }

    if ($checked -lt 15) {
        throw "Expected at least 15 UIA interactive controls on MainForm, found $checked."
    }
    if ($unnamedList.Count -gt 0) {
        throw "Found $($unnamedList.Count) unnamed UIA interactive control(s): $($unnamedList -join '; ')"
    }
    if (-not $seekSliderFound) {
        throw "Could not find UIA Seek Slider control."
    }

    # Verify Playback menu items (Chapters hidden without chaptered media; Resume Playback & Picture & Sound named/focusable)
    $playbackTop = Find-TopMenuItem -MainEl $main1 -TopMenuName 'Playback'
    if (-not $playbackTop) {
        throw "Top menu item 'Playback' not found in Session 1 UIA tree."
    }
    $pbExpandPat = $null
    if ($playbackTop.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pbExpandPat)) {
        $pbExpandPat.Expand()
    }
    else {
        $pbInvPat = $null
        if ($playbackTop.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pbInvPat)) {
            $pbInvPat.Invoke()
        }
    }
    $resumeMenuItem = $null
    $picSoundMenuItem = $null
    $chaptersMenuItem = $null
    $menuDeadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $menuDeadline) {
        $resumeMenuItem = Find-MenuItemInProcess -MainEl $main1 -TopMenuItem $playbackTop -MainHwnd $hwnd1 -ProcessId $p1.Id -TargetName 'Resume Playback'
        $picSoundMenuItem = Find-MenuItemInProcess -MainEl $main1 -TopMenuItem $playbackTop -MainHwnd $hwnd1 -ProcessId $p1.Id -TargetName 'Picture & Sound...'
        $chaptersMenuItem = Find-MenuItemInProcess -MainEl $main1 -TopMenuItem $playbackTop -MainHwnd $hwnd1 -ProcessId $p1.Id -TargetName 'Chapters'
        if ($resumeMenuItem -and $picSoundMenuItem) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $resumeMenuItem -or -not $resumeMenuItem.Current.IsEnabled -or -not $resumeMenuItem.Current.IsKeyboardFocusable) {
        throw "Playback > 'Resume Playback' missing, disabled, or not keyboard focusable."
    }
    if (-not $picSoundMenuItem -or -not $picSoundMenuItem.Current.IsEnabled -or -not $picSoundMenuItem.Current.IsKeyboardFocusable) {
        throw "Playback > 'Picture & Sound...' missing, disabled, or not keyboard focusable."
    }
    if ($chaptersMenuItem) {
        throw "Playback > 'Chapters' should remain hidden when no chaptered media is loaded."
    }
    if ($pbExpandPat) {
        try { $pbExpandPat.Collapse() } catch { }
    }
    Start-Sleep -Milliseconds 100
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd1)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 150

    if (-not $playEl) {
        throw "Could not find 'Play' button in Session 1 UIA tree to focus MainForm."
    }
    $playEl.SetFocus()
    $playFocusDeadline = (Get-Date).AddMilliseconds(1500)
    $playFocused = $null
    while ((Get-Date) -lt $playFocusDeadline) {
        $playFocused = Test-FocusInSubtree -Target $playEl -ControlWalker $walker -ProcessId $p1.Id -ExpectedName 'Play'
        if ($playFocused) { break }
        Start-Sleep -Milliseconds 25
    }
    if (-not $playFocused) {
        throw "Failed to focus 'Play' button inside MainForm before sending Ctrl+E (fg=$([UiaWin32Helper]::GetForegroundWindow()), expected=$hwnd1)."
    }

    # Open Picture & Sound dialog via keyboard (Ctrl+E), verify all 19 controls + focus + Esc close
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd1)
    [UiaWin32Helper]::SendCtrlKey(0x45)

    $picDlgWin = $null
    $dlgDeadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlgDeadline) {
        $picDlgWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p1.Id) |
            Where-Object { $_.Hwnd -ne $hwnd1 -and $_.Title -eq 'Picture & Sound' } |
            Select-Object -First 1
        if ($picDlgWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $picDlgWin) {
        $fg = [UiaWin32Helper]::GetForegroundWindow()
        $focusDesc = '<null>'
        try {
            $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
            if ($cur) { $focusDesc = "pid=$($cur.Current.ProcessId) name='$($cur.Current.Name)' type=$($cur.Current.ControlType.ProgrammaticName)" }
        }
        catch { }
        throw "Ctrl+E did not open 'Picture & Sound' dialog within 10s (fg=$fg, main=$hwnd1, focus=$focusDesc)."
    }

    $picDlgEl = [System.Windows.Automation.AutomationElement]::FromHandle($picDlgWin.Hwnd)
    if (-not $picDlgEl) {
        throw "Failed to attach UIA element to 'Picture & Sound' dialog."
    }

    $dlgInteractiveTypes = $interactiveTypes + @([System.Windows.Automation.ControlType]::CheckBox)
    $dlgAll = $picDlgEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $dlgUnnamed = New-Object System.Collections.Generic.List[string]
    $dlgByName = @{}
    foreach ($el in $dlgAll) {
        $ct = $el.Current.ControlType
        if ($dlgInteractiveTypes -notcontains $ct) { continue }
        $parent = $null
        try { $parent = $walker.GetParent($el) } catch { }
        if ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar) {
            continue
        }
        $elName = [string]$el.Current.Name
        if ([string]::IsNullOrWhiteSpace($elName)) {
            $dlgUnnamed.Add("$($ct.ProgrammaticName) (AutomationId=$($el.Current.AutomationId), Class=$($el.Current.ClassName))")
            continue
        }
        if (-not $dlgByName.ContainsKey($elName)) {
            $dlgByName[$elName] = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        }
        $dlgByName[$elName].Add($el)
    }
    if ($dlgUnnamed.Count -gt 0) {
        throw "Found $($dlgUnnamed.Count) unnamed UIA interactive control(s) in Picture & Sound dialog: $($dlgUnnamed -join '; ')"
    }

    $requiredPicSoundControls = @(
        'Brightness',
        'Contrast',
        'Saturation',
        'Gamma',
        'Enable Equalizer',
        'Equalizer preset',
        'Equalizer preamp',
        'Equalizer 60 Hz',
        'Equalizer 170 Hz',
        'Equalizer 310 Hz',
        'Equalizer 600 Hz',
        'Equalizer 1 kHz',
        'Equalizer 3 kHz',
        'Equalizer 6 kHz',
        'Equalizer 12 kHz',
        'Equalizer 14 kHz',
        'Equalizer 16 kHz',
        'Reset Picture and Sound',
        'Close'
    )
    $picSoundFocusables = @{}
    foreach ($reqName in $requiredPicSoundControls) {
        if (-not $dlgByName.ContainsKey($reqName)) {
            throw "Required Picture & Sound control '$reqName' missing from UIA tree."
        }
        $target = $dlgByName[$reqName] | Where-Object { $_.Current.IsEnabled -and $_.Current.IsKeyboardFocusable } | Select-Object -First 1
        if (-not $target) {
            throw "Required Picture & Sound control '$reqName' is disabled or not keyboard focusable."
        }
        $picSoundFocusables[$reqName] = $target
    }

    [void][UiaWin32Helper]::SetForegroundWindow($picDlgWin.Hwnd)
    Start-Sleep -Milliseconds 100
    $picSoundFocusTargets = @('Brightness', 'Enable Equalizer', 'Equalizer preset', 'Reset Picture and Sound', 'Close')
    $picSoundFocusCount = 0
    foreach ($fn in $picSoundFocusTargets) {
        $ft = $picSoundFocusables[$fn]
        $ft.SetFocus()
        $fDeadline = (Get-Date).AddMilliseconds(1500)
        $landed = $null
        while ((Get-Date) -lt $fDeadline) {
            $landed = Test-FocusInSubtree -Target $ft -ControlWalker $walker -ProcessId $p1.Id -ExpectedName $fn
            if ($landed) { break }
            Start-Sleep -Milliseconds 25
        }
        if (-not $landed) {
            throw "Focus did not land on Picture & Sound control '$fn'."
        }
        $picSoundFocusCount++
    }

    [void][UiaWin32Helper]::SetForegroundWindow($picDlgWin.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    $dlgCloseDeadline = [DateTime]::UtcNow.AddSeconds(10)
    $dlgClosed = $false
    while ([DateTime]::UtcNow -lt $dlgCloseDeadline) {
        $still = [UiaWin32Helper]::GetVisibleWindowsForProcess($p1.Id) | Where-Object { $_.Hwnd -eq $picDlgWin.Hwnd }
        if (-not $still) {
            $dlgClosed = $true
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $dlgClosed) {
        throw "Picture & Sound dialog did not close cleanly after Esc within 10s."
    }

    Close-Cleanly -Proc $p1 -Hwnd $hwnd1

    $s1DbPath = Join-Path $s1Profile 'playlist.db'
    $s1SettingsPath = Join-Path $s1Profile 'settings.json'
    $s1ModelsDir = Join-Path $s1Profile 'Models'
    if (-not (Test-Path $s1SettingsPath)) {
        throw "Expected settings.json after clean exit at $s1SettingsPath."
    }

    $userVer = [int](Invoke-SqliteQueryJson -DbPath $s1DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('PRAGMA user_version').fetchone()[0])")
    if ($userVer -ne 5) {
        throw "Expected playlist.db user_version == 5, got $userVer."
    }
    $posTableExists = [int](Invoke-SqliteQueryJson -DbPath $s1DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM sqlite_master WHERE type=? AND name=?', ('table', 'PlaybackPositions')).fetchone()[0])")
    if ($posTableExists -ne 1) {
        throw "Expected PlaybackPositions table in playlist.db."
    }

    $s1Settings = Get-Content -Path $s1SettingsPath -Encoding UTF8 | ConvertFrom-Json
    if ([string]$s1Settings.SettingsVersion -ne '6') {
        throw "Expected SettingsVersion == '6', got '$($s1Settings.SettingsVersion)'."
    }
    if ($s1Settings.ResumePlayback -ne $true) {
        throw "Expected ResumePlayback=true on fresh first run."
    }
    if ($s1Settings.FaceAnalysisEnabled -ne $false -or $s1Settings.FaceAnalysisConsentAccepted -ne $false) {
        throw "Expected FaceAnalysisEnabled=false and FaceAnalysisConsentAccepted=false on fresh first run."
    }

    $modelsCount = if (Test-Path $s1ModelsDir) { (Get-ChildItem -Path $s1ModelsDir -File).Count } else { 0 }
    if ($modelsCount -ne 0) {
        throw "Expected 0 model downloads on first run without consent, found $modelsCount file(s)."
    }

    Write-UiaLog "S1_PASS=True EXIT=0 USER_VER=$userVer SETTINGS_VER=$($s1Settings.SettingsVersion) RESUME=$($s1Settings.ResumePlayback) CONSENT=$($s1Settings.FaceAnalysisConsentAccepted) FACE_ON=$($s1Settings.FaceAnalysisEnabled) MODELS_COUNT=$modelsCount UIA_CHECKED=$checked UIA_UNNAMED=0 PIC_SOUND_UIA=$($requiredPicSoundControls.Count) PIC_SOUND_FOCUS=$picSoundFocusCount SEEK_SLIDER=$seekSliderFound SEEK_PATTERNS=$seekPatterns"

    # ================================================================
    # Session 2: Consent decline/accept, SFace-only default scan, DPAPI, Clear Playlist & Clear Face Data
    # ================================================================
    Write-UiaLog "Starting Session 2 (consent, permissive SFace scan, DPAPI, clear actions) with MEDIAPLAYER_DATA_DIR=$s2Profile"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s2Profile, 'Process')
    $p2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$sampleVideo`"" -PassThru
    $spawnedProcs.Add($p2)

    $hwnd2 = Wait-UntilReady -Proc $p2 -ProfileDir $s2Profile -TimeoutSeconds 60
    $main2 = Get-MainAutomationElement -Hwnd $hwnd2 -ProcessId $p2.Id
    $s2DbPath = Join-Path $s2Profile 'playlist.db'
    $s2ModelsDir = Join-Path $s2Profile 'Models'

    # Wait for MediaFiles == 1 in playlist.db.
    $mediaCount = 0
    $mediaDeadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $mediaDeadline) {
        $mediaCount = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0])")
        if ($mediaCount -ge 1) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($mediaCount -lt 1) {
        throw "Expected MediaFiles >= 1 after launching with sample clip, got $mediaCount."
    }
    Write-UiaLog "[S2] After add: MediaFiles=$mediaCount"

    # 1) Decline consent -> scan blocked, 0 models downloaded.
    $tDecline = Start-MenuClickAsync -MainEl $main2 -MainHwnd $hwnd2 -ProcessId $p2.Id -TopMenu 'Tools' -SubMenu 'Scan Playlist for Faces'
    Confirm-ModalDialog -ProcessId $p2.Id -TitleContains 'Face Analysis Notice' -ButtonId ([UiaWin32Helper]::IDNO) -ButtonText 'No' -TimeoutSeconds 15
    $tDecline.Wait(5000) | Out-Null
    Start-Sleep -Seconds 2

    $subjAfterDecline = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM FaceSubjects').fetchone()[0])")
    $modelsAfterDecline = if (Test-Path $s2ModelsDir) { (Get-ChildItem -Path $s2ModelsDir -File).Count } else { 0 }
    if ($subjAfterDecline -ne 0 -or $modelsAfterDecline -ne 0) {
        throw "Declining consent did not block scan/downloads (FaceSubjects=$subjAfterDecline, Models=$modelsAfterDecline)."
    }
    Write-UiaLog "[S2] Consent decline blocked scan cleanly (FaceSubjects=0, Models=0)."

    # 2) Accept consent -> downloads ONLY MIT YuNet + Apache-2.0 SFace and stores DPAPI MPDP embeddings.
    $tAccept = Start-MenuClickAsync -MainEl $main2 -MainHwnd $hwnd2 -ProcessId $p2.Id -TopMenu 'Tools' -SubMenu 'Scan Playlist for Faces'
    Confirm-ModalDialog -ProcessId $p2.Id -TitleContains 'Face Analysis Notice' -ButtonId ([UiaWin32Helper]::IDYES) -ButtonText 'Yes' -TimeoutSeconds 15
    $tAccept.Wait(5000) | Out-Null

    $scanDeadline = [DateTime]::UtcNow.AddSeconds(180)
    $s2LogPath = Join-Path $s2Profile 'Logs\app.log'
    $subjAfterScan = 0
    while ([DateTime]::UtcNow -lt $scanDeadline) {
        if ($p2.HasExited) {
            throw "MediaPlayer.exe exited unexpectedly during face scan with code $($p2.ExitCode)."
        }
        if (Test-Path $s2LogPath) {
            try {
                $fs = [System.IO.File]::Open($s2LogPath, 'Open', 'Read', 'ReadWrite')
                try {
                    $sr = New-Object System.IO.StreamReader($fs)
                    $logTxt = $sr.ReadToEnd()
                    if ($logTxt -match 'Playlist face scan failed:.*') {
                        throw "Face scan failed in Session 2: $($Matches[0])"
                    }
                }
                finally {
                    $fs.Dispose()
                }
            }
            catch [System.IO.IOException] { }
        }
        $subjAfterScan = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM FaceSubjects').fetchone()[0])")
        $vfsAfterScan = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM VideoFaceSubjects').fetchone()[0])")
        $yunetPresent = Test-Path (Join-Path $s2ModelsDir 'face_detection_yunet_2023mar.onnx')
        $sfacePresent = Test-Path (Join-Path $s2ModelsDir 'face_recognition_sface_2021dec.onnx')
        if ($subjAfterScan -ge 1 -and $vfsAfterScan -ge 1 -and $yunetPresent -and $sfacePresent) {
            Start-Sleep -Milliseconds 750
            break
        }
        Start-Sleep -Seconds 1
    }
    if ($subjAfterScan -lt 1) {
        throw "Expected FaceSubjects >= 1 after accepting consent and running scan within 180s."
    }

    $downloadedModels = if (Test-Path $s2ModelsDir) {
        Get-ChildItem -Path $s2ModelsDir -Filter '*.onnx' -File | Select-Object -ExpandProperty Name | Sort-Object
    } else { @() }
    $allowedDefaults = @('face_detection_yunet_2023mar.onnx', 'face_recognition_sface_2021dec.onnx')
    foreach ($m in $downloadedModels) {
        if ($allowedDefaults -notcontains $m) {
            throw "Unexpected non-default model downloaded during default scan: $m"
        }
    }
    if ($downloadedModels.Count -ne 2) {
        throw "Expected exact 2 default models (YuNet + SFace), found: $($downloadedModels -join ', ')"
    }

    $dpapiPrefix = Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); rows=c.execute('SELECT hex(substr(EmbeddingBlob, 1, 16)) FROM FaceSubjects').fetchall(); assert rows and all(r[0] and r[0].startswith('4D50445001000000') for r in rows), f'Bad DPAPI header: {rows}'; print(rows[0][0])"
    Write-UiaLog "[S2] After SFace scan: FaceSubjects=$subjAfterScan DPAPI=$dpapiPrefix Models=$($downloadedModels -join ',')"

    # 3) File > Clear Playlist... preserves FaceSubjects (D-1).
    $tClearPl = Start-MenuClickAsync -MainEl $main2 -MainHwnd $hwnd2 -ProcessId $p2.Id -TopMenu 'File' -SubMenu 'Clear Playlist...'
    Confirm-ModalDialog -ProcessId $p2.Id -TitleContains 'Clear Playlist' -ButtonId ([UiaWin32Helper]::IDYES) -ButtonText 'Yes' -TimeoutSeconds 15
    $tClearPl.Wait(5000) | Out-Null

    $mediaAfterClearPl = -1
    $subjAfterClearPl = 0
    $plDeadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $plDeadline) {
        $mediaAfterClearPl = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0])")
        $subjAfterClearPl = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM FaceSubjects').fetchone()[0])")
        if ($mediaAfterClearPl -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($mediaAfterClearPl -ne 0 -or $subjAfterClearPl -lt 1) {
        throw "Clear Playlist invariant failed (MediaFiles=$mediaAfterClearPl, FaceSubjects=$subjAfterClearPl)."
    }
    Write-UiaLog "[S2] After Clear Playlist: MediaFiles=$mediaAfterClearPl FaceSubjects=$subjAfterClearPl"

    # 4) Tools > Clear Face Data... deletes FaceSubjects and VideoFaceSubjects.
    $tClearFace = Start-MenuClickAsync -MainEl $main2 -MainHwnd $hwnd2 -ProcessId $p2.Id -TopMenu 'Tools' -SubMenu 'Clear Face Data...'
    Confirm-ModalDialog -ProcessId $p2.Id -TitleContains 'Clear Face Data' -ButtonId ([UiaWin32Helper]::IDYES) -ButtonText 'Yes' -TimeoutSeconds 15
    $tClearFace.Wait(5000) | Out-Null

    $subjAfterClearFace = -1
    $vfsAfterClearFace = -1
    $cfDeadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $cfDeadline) {
        $subjAfterClearFace = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM FaceSubjects').fetchone()[0])")
        $vfsAfterClearFace = [int](Invoke-SqliteQueryJson -DbPath $s2DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM VideoFaceSubjects').fetchone()[0])")
        if ($subjAfterClearFace -eq 0 -and $vfsAfterClearFace -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($subjAfterClearFace -ne 0 -or $vfsAfterClearFace -ne 0) {
        throw "Clear Face Data did not erase rows (FaceSubjects=$subjAfterClearFace, VideoFaceSubjects=$vfsAfterClearFace)."
    }

    Close-Cleanly -Proc $p2 -Hwnd $hwnd2
    Write-UiaLog "S2_PASS=True EXIT=0 MEDIA_ADD=$mediaCount SUBJ_DECLINE=$subjAfterDecline SUBJ_SCAN=$subjAfterScan HAS_MPDP=True DPAPI_PREFIX=$dpapiPrefix MODELS=$($downloadedModels -join ',') MEDIA_AFTER_CLEAR_PL=$mediaAfterClearPl SUBJ_AFTER_CLEAR_PL=$subjAfterClearPl SUBJ_AFTER_CLEAR_FACE=$subjAfterClearFace VFS_AFTER_CLEAR_FACE=$vfsAfterClearFace"

    # ================================================================
    # Session 3: Forced high-contrast session (MEDIAPLAYER_FORCE_HIGH_CONTRAST=1)
    # ================================================================
    Write-UiaLog "Starting Session 3 (forced high-contrast session) with MEDIAPLAYER_DATA_DIR=$s3Profile"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s3Profile, 'Process')
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', '1', 'Process')
    $p3 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p3)

    $hwnd3 = Wait-UntilReady -Proc $p3 -ProfileDir $s3Profile -TimeoutSeconds 60
    $s3LogPath = Join-Path $s3Profile 'Logs\app.log'
    $hcLogVerified = $false
    if (Test-Path $s3LogPath) {
        $fs3 = [System.IO.File]::Open($s3LogPath, 'Open', 'Read', 'ReadWrite')
        try {
            $sr3 = New-Object System.IO.StreamReader($fs3)
            $hcLogText = $sr3.ReadToEnd()
            $hcLogVerified = $hcLogText.Contains('High Contrast theme active (SystemColors)')
        }
        finally {
            $fs3.Dispose()
        }
    }
    if (-not $hcLogVerified) {
        throw "Session 3 did not record 'High Contrast theme active (SystemColors)' in $s3LogPath."
    }

    $main3 = Get-MainAutomationElement -Hwnd $hwnd3 -ProcessId $p3.Id
    $all3 = $main3.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $hcChecked = 0
    $hcUnnamedList = New-Object System.Collections.Generic.List[string]
    $hcDiscoveredSummary = New-Object System.Collections.Generic.List[string]
    $hcSeekSliderFound = $false
    $hcElementsByName = @{}

    foreach ($el in $all3) {
        $ct = $el.Current.ControlType
        if ($interactiveTypes -notcontains $ct) { continue }
        $parent = $null
        try { $parent = $walker.GetParent($el) } catch { }
        if ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar) {
            continue
        }
        $hcChecked++
        $name = [string]$el.Current.Name
        if ([string]::IsNullOrWhiteSpace($name)) {
            $hcUnnamedList.Add("$($ct.ProgrammaticName) (AutomationId=$($el.Current.AutomationId), Class=$($el.Current.ClassName))")
        }
        else {
            $hcDiscoveredSummary.Add("$name [$($ct.ProgrammaticName), En=$($el.Current.IsEnabled), KF=$($el.Current.IsKeyboardFocusable)]")
            if (-not $hcElementsByName.ContainsKey($name)) {
                $hcElementsByName[$name] = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
            }
            $hcElementsByName[$name].Add($el)
        }
        if ($name -eq 'Play' -and $ct -eq [System.Windows.Automation.ControlType]::Button) {
            $playEl = $el
        }
        if ($name -eq 'Seek') {
            if ($ct -ne [System.Windows.Automation.ControlType]::Slider) {
                throw "Forced high-contrast session Seek control has ControlType $($ct.ProgrammaticName), expected ControlType.Slider."
            }
            $hasVal = $el.GetSupportedPatterns() | Where-Object { $_.Id -eq [System.Windows.Automation.ValuePattern]::Pattern.Id }
            if (-not $hasVal) {
                throw "Forced high-contrast session Seek Slider does not expose ValuePattern."
            }
            $hcSeekSliderFound = $true
        }
    }

    if ($hcChecked -lt 15) {
        throw "Expected at least 15 UIA interactive controls in forced high-contrast session, found $hcChecked."
    }
    if ($hcUnnamedList.Count -gt 0) {
        throw "Found $($hcUnnamedList.Count) unnamed UIA interactive control(s) in forced high-contrast session: $($hcUnnamedList -join '; ')"
    }
    if (-not $hcSeekSliderFound) {
        throw "Could not find UIA Seek Slider control in forced high-contrast session."
    }

    $requiredFocusableNames = @(
        'Playlist',
        'Playlist metadata filter',
        'Metadata filter field',
        'Play',
        'Stop',
        'Next',
        'Previous',
        'Seek',
        'Volume',
        'Mute',
        'Shuffle',
        'Repeat'
    )
    $hcFocusableByName = @{}
    foreach ($reqName in $requiredFocusableNames) {
        if (-not $hcElementsByName.ContainsKey($reqName)) {
            throw "Required UIA control '$reqName' not found in forced high-contrast session. Discovered: $($hcDiscoveredSummary -join '; ')"
        }
        $targetEl = $hcElementsByName[$reqName] | Where-Object { $_.Current.IsEnabled -and $_.Current.IsKeyboardFocusable } | Select-Object -First 1
        if (-not $targetEl) {
            throw "Required UIA control '$reqName' has no enabled, keyboard-focusable element in forced high-contrast session. Discovered: $($hcDiscoveredSummary -join '; ')"
        }
        $hcFocusableByName[$reqName] = $targetEl
    }

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd3)
    Start-Sleep -Milliseconds 100

    $focusTargets = @('Playlist metadata filter', 'Play', 'Seek', 'Volume', 'Playlist')
    $focusVerifiedCount = 0
    foreach ($focusName in $focusTargets) {
        $targetEl = $hcFocusableByName[$focusName]
        $targetEl.SetFocus()
        $focusDeadline = (Get-Date).AddMilliseconds(1500)
        $landed = $null
        while ((Get-Date) -lt $focusDeadline) {
            $landed = Test-FocusInSubtree -Target $targetEl -ControlWalker $walker -ProcessId $p3.Id -ExpectedName $focusName
            if ($landed) { break }
            Start-Sleep -Milliseconds 25
        }
        if (-not $landed) {
            $actualFocusDesc = '<null>'
            try {
                $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
                if ($cur) {
                    $actualFocusDesc = "$($cur.Current.Name) [$($cur.Current.ControlType.ProgrammaticName), Id=$($cur.Current.AutomationId)]"
                }
            }
            catch { }
            throw "Focus did not land on '$focusName' in forced high-contrast session; FocusedElement=$actualFocusDesc"
        }
        Write-UiaLog "[S3] Focus landed on '$focusName' -> '$($landed.Current.Name)' [$($landed.Current.ControlType.ProgrammaticName)]"
        $focusVerifiedCount++
    }

    Close-Cleanly -Proc $p3 -Hwnd $hwnd3
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', $null, 'Process')
    Write-UiaLog "S3_HC_PASS=True EXIT=0 UIA_CHECKED=$hcChecked UIA_UNNAMED=0 SEEK_SLIDER=$hcSeekSliderFound FOCUS_VERIFIED=$focusVerifiedCount"
    Write-UiaLog "ALL_UIA_CHECKS_PASSED=True"
}
finally {
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $prevDataDir, 'Process')
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', $prevForceHc, 'Process')
    foreach ($p in $spawnedProcs) {
        try {
            if ($p -and -not $p.HasExited) { $p.Kill() }
        }
        catch { }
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
    try {
        if (Test-Path $workRoot) { Remove-Item -Path $workRoot -Recurse -Force -ErrorAction SilentlyContinue }
    }
    catch { }
}
