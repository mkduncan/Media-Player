<#
.SYNOPSIS
    Runs a four-session clean-profile Windows UI Automation verification against a built MediaPlayer.exe
    (normal clean first run, consent/SFace/DPAPI/clear, a forced high-contrast session, and a three-chapter clip session).
    Uses isolated temporary profile directories and short synthetic clips generated with FFmpeg;
    never reads or modifies %LocalAppData%\MediaPlayer.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,

    [string]$PortraitSourcePath = '',

    [string]$CropFilter = 'crop=640:360:690:185,format=yuv420p',

    [string]$PseudoLocaleExePath = '',

    [switch]$PseudoLocaleOnly,

    # Runs one session alone, e.g. '4f' (the letters are in the headings of the sessions).
    [string]$OnlySession = '',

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
    if (-not [string]::IsNullOrWhiteSpace($PseudoLocaleExePath)) {
        $fwdArgs += @('-PseudoLocaleExePath', $PseudoLocaleExePath)
    }
    if ($PseudoLocaleOnly) {
        $fwdArgs += '-PseudoLocaleOnly'
    }
    if ($OnlySession) {
        $fwdArgs += @('-OnlySession', $OnlySession)
    }
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        $fwdArgs += @('-LogFile', $LogFile)
    }
    & $ps51 @fwdArgs
    exit $LASTEXITCODE
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
try { [System.Windows.Forms.Application]::EnableVisualStyles() } catch { }

Add-Type -ReferencedAssemblies @('UIAutomationClient', 'UIAutomationTypes') -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

[ComImport, Guid("C7CB2637-E6C2-4D0C-85DE-4948C02175C7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationNotificationEventHandler
{
    [PreserveSig]
    int HandleNotificationEvent(
        IntPtr sender,
        int notificationKind,
        int notificationProcessing,
        [MarshalAs(UnmanagedType.BStr)] string displayString,
        [MarshalAs(UnmanagedType.BStr)] string activityId);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class UiaNotificationEventHandler : IUIAutomationNotificationEventHandler
{
    public readonly ConcurrentQueue<string> Messages = new ConcurrentQueue<string>();

    public int HandleNotificationEvent(
        IntPtr sender,
        int notificationKind,
        int notificationProcessing,
        string displayString,
        string activityId)
    {
        Messages.Enqueue(displayString ?? string.Empty);
        return 0;
    }
}

public sealed class UiaNotificationListener : IDisposable
{
    private static readonly Guid CLSID_CUIAutomation8 = new Guid("E22AD333-B25F-460C-83D0-0581107395C9");
    private static readonly Guid IID_IUIAutomation5 = new Guid("25F700C8-D816-4057-A9DC-3CBDEE77E256");
    private const uint CLSCTX_INPROC_SERVER = 1;
    private const int TreeScopeSubtree = 7;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ElementFromHandleDelegate(IntPtr self, IntPtr hwnd, out IntPtr element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddNotificationEventHandlerDelegate(IntPtr self, IntPtr element, int scope, IntPtr cacheRequest, IntPtr handler);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveNotificationEventHandlerDelegate(IntPtr self, IntPtr element, IntPtr handler);

    private static T GetVtbl<T>(IntPtr comObj, int slot) where T : class
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comObj);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T));
    }

    private readonly UiaNotificationEventHandler _handler = new UiaNotificationEventHandler();
    private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
    private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
    private readonly Thread _thread;
    private Exception _initError;

    public UiaNotificationListener(IntPtr hwnd)
    {
        _thread = new Thread(() =>
        {
            IntPtr uia5 = IntPtr.Zero;
            IntPtr element = IntPtr.Zero;
            IntPtr handlerPtr = IntPtr.Zero;
            try
            {
                Guid clsid = CLSID_CUIAutomation8;
                Guid iid = IID_IUIAutomation5;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out uia5);
                if (hr != 0) throw new COMException("CoCreateInstance(CUIAutomation8/IUIAutomation5) failed", hr);
                hr = GetVtbl<ElementFromHandleDelegate>(uia5, 6)(uia5, hwnd, out element);
                if (hr != 0) throw new COMException("IUIAutomation5.ElementFromHandle failed", hr);
                handlerPtr = Marshal.GetComInterfaceForObject(_handler, typeof(IUIAutomationNotificationEventHandler));
                hr = GetVtbl<AddNotificationEventHandlerDelegate>(uia5, 68)(uia5, element, TreeScopeSubtree, IntPtr.Zero, handlerPtr);
                if (hr != 0) throw new COMException("IUIAutomation5.AddNotificationEventHandler failed", hr);
            }
            catch (Exception ex)
            {
                _initError = ex;
            }
            finally
            {
                _ready.Set();
            }

            if (_initError == null)
            {
                // Keep the MTA thread alive so COM preserves the event handler registration until Dispose().
                _stop.Wait();
                try
                {
                    GetVtbl<RemoveNotificationEventHandlerDelegate>(uia5, 69)(uia5, element, handlerPtr);
                }
                catch { }
            }

            if (handlerPtr != IntPtr.Zero) Marshal.Release(handlerPtr);
            if (element != IntPtr.Zero) Marshal.Release(element);
            if (uia5 != IntPtr.Zero) Marshal.Release(uia5);
        });
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.IsBackground = true;
        _thread.Start();
        _ready.Wait();
        if (_initError != null)
        {
            _stop.Set();
            _thread.Join(3000);
            _ready.Dispose();
            _stop.Dispose();
            throw _initError;
        }
    }

    public void Clear()
    {
        string ignored;
        while (_handler.Messages.TryDequeue(out ignored)) { }
    }

    public string[] DrainMessages()
    {
        var list = new List<string>();
        string message;
        while (_handler.Messages.TryDequeue(out message))
        {
            list.Add(message);
        }
        return list.ToArray();
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(3000);
        _ready.Dispose();
        _stop.Dispose();
    }
}

public static class UiaWin32Helper
{
    public static Task InvokeElementAsync(InvokePattern pattern)
    {
        return Task.Run(() =>
        {
            pattern.Invoke();
        });
    }

    // Runs until the returned function is called, which says when the window did not answer for 50 ms or more.
    public static Func<string> WatchAnswers(IntPtr hWnd)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool[] stop = { false };
        var gaps = new List<string>();
        var watch = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop[0]))
            {
                long asked = clock.ElapsedMilliseconds;
                IntPtr res;
                SendMessageTimeout(hWnd, 0, IntPtr.Zero, null, 0, 10000, out res);
                long answered = clock.ElapsedMilliseconds;
                if (answered - asked >= 50) gaps.Add(asked + "-" + answered);
                Thread.Sleep(5);
            }
        });
        return () => { Volatile.Write(ref stop[0], true); watch.Wait(); return string.Join(" ", gaps.ToArray()); };
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetDlgCtrlID(IntPtr hWnd);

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
    public static extern bool SetCursorPos(int X, int Y);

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
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;

    private static INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0u;
        if (vk >= 0x21 && vk <= 0x2E)
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
        }
        var input = new INPUT
        {
            type = INPUT_KEYBOARD
        };
        input.u.ki = new KEYBDINPUT
        {
            wVk = vk,
            wScan = 0,
            dwFlags = flags,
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

    // One key after another, as a person presses them. A window that has just come to the front can get keys that are all
    // sent at once when Alt is already up again, and then no menu opens.
    public static void SendAltKey(ushort vk)
    {
        foreach (var input in new[]
        {
            MakeKeyInput(VK_MENU, false),
            MakeKeyInput(vk, false),
            MakeKeyInput(vk, true),
            MakeKeyInput(VK_MENU, true)
        })
        {
            if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT))) != 1)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for Alt+" + vk);
            }
            System.Threading.Thread.Sleep(60);
        }
    }

    public static void SendCtrlShiftKey(ushort vk)
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_CONTROL, false),
            MakeKeyInput(VK_SHIFT, false),
            MakeKeyInput(vk, false),
            MakeKeyInput(vk, true),
            MakeKeyInput(VK_SHIFT, true),
            MakeKeyInput(VK_CONTROL, true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != inputs.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for Ctrl+Shift+" + vk);
        }
    }

    public static void SendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            var down = new INPUT { type = INPUT_KEYBOARD };
            down.u.ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE, time = 0, dwExtraInfo = IntPtr.Zero };
            var up = new INPUT { type = INPUT_KEYBOARD };
            up.u.ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, time = 0, dwExtraInfo = IntPtr.Zero };
            inputs.Add(down);
            inputs.Add(up);
        }
        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(INPUT)));
        if (sent != arr.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for SendText");
        }
    }

    public static void SendShiftKey(ushort vk)
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_SHIFT, false),
            MakeKeyInput(vk, false),
            MakeKeyInput(vk, true),
            MakeKeyInput(VK_SHIFT, true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != inputs.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for Shift+" + vk);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageRect(IntPtr hWnd, int msg, IntPtr wParam, ref NativeRect lParam);

    private const int TBM_GETTHUMBRECT = 0x0419;
    private const int TBM_GETCHANNELRECT = 0x041A;

    public static void GetTrackBarTickGeometry(
        IntPtr hWnd,
        int clientWidth,
        int clientHeight,
        out int trackLeft,
        out int trackWidth,
        out int aboveTop,
        out int aboveBottom,
        out int belowTop,
        out int belowBottom)
    {
        int chTop;
        int chBottom;
        uint winPid;
        GetWindowThreadProcessId(hWnd, out winPid);
        if (hWnd == IntPtr.Zero || winPid != (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
        {
            throw new InvalidOperationException("GetTrackBarTickGeometry requires an in-process TrackBar HWND (TBM_GETCHANNELRECT/TBM_GETTHUMBRECT cannot cross process boundaries).");
        }
        NativeRect channel = new NativeRect();
        NativeRect thumb = new NativeRect();
        SendMessageRect(hWnd, TBM_GETCHANNELRECT, IntPtr.Zero, ref channel);
        SendMessageRect(hWnd, TBM_GETTHUMBRECT, IntPtr.Zero, ref thumb);
        if (channel.Right > channel.Left)
        {
            int halfThumb = Math.Max(0, (thumb.Right - thumb.Left) / 2);
            trackLeft = channel.Left + halfThumb;
            trackWidth = Math.Max(1, (channel.Right - channel.Left) - (halfThumb * 2));
            chTop = channel.Top;
            chBottom = channel.Bottom;
        }
        else
        {
            int margin = Math.Min(8, Math.Max(0, clientWidth / 4));
            trackLeft = margin;
            trackWidth = Math.Max(1, clientWidth - (margin * 2));
            chTop = Math.Max(0, (clientHeight / 2) - 2);
            chBottom = Math.Min(clientHeight - 1, (clientHeight / 2) + 2);
        }

        aboveTop = Math.Max(1, chTop - 5);
        int aboveHeight = Math.Max(0, chTop - aboveTop);
        belowTop = Math.Max(chBottom, aboveTop + aboveHeight);
        int rawBelowBottom = Math.Min(clientHeight - 2, belowTop + 4);
        int belowHeight = Math.Max(0, rawBelowBottom - belowTop + 1);
        if (aboveHeight + belowHeight < 4)
        {
            aboveTop = Math.Max(1, chTop - 5);
            aboveBottom = Math.Min(clientHeight - 2, chBottom + 4);
            belowTop = 0;
            belowBottom = -1;
        }
        else
        {
            aboveBottom = aboveTop + aboveHeight - 1;
            belowBottom = rawBelowBottom;
        }
    }

    private const uint WM_GETTEXT = 0x000D;

    public static string GetControlText(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(256);
        SendMessage(hWnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb);
        return sb.ToString();
    }

    public const uint WM_CLOSE = 0x0010;
    public const uint WM_COMMAND = 0x0111;
    public const uint BM_CLICK = 0x00F5;
    public const int IDOK = 1;
    public const int IDCANCEL = 2;
    public const int IDYES = 6;
    public const int IDNO = 7;

    public static string GetControlTextLong(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(4096);
        SendMessage(hWnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb);
        string text = sb.ToString();
        if (string.IsNullOrEmpty(text))
        {
            sb.Length = 0;
            GetWindowText(hWnd, sb, sb.Capacity);
            text = sb.ToString();
        }
        return text;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WIN_RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out WIN_RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    public static IntPtr FindSaveDialogFileNameEdit(IntPtr dlgHwnd, string expectedCurrentSubstring)
    {
        if (dlgHwnd == IntPtr.Zero) return IntPtr.Zero;
        IntPtr match = IntPtr.Zero;
        EnumChildWindows(dlgHwnd, (child, _) =>
        {
            var cls = new StringBuilder(64);
            GetClassName(child, cls, cls.Capacity);
            if (string.Equals(cls.ToString(), "Edit", StringComparison.OrdinalIgnoreCase) && IsWindowVisible(child))
            {
                string text = GetControlTextLong(child);
                if (!string.IsNullOrEmpty(text) &&
                    text.IndexOf(expectedCurrentSubstring, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    match = child;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return match;
    }

    public static bool ClickControlCenter(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        WIN_RECT rc;
        if (!GetWindowRect(hWnd, out rc)) return false;
        int cx = (rc.Left + rc.Right) / 2;
        int cy = (rc.Top + rc.Bottom) / 2;
        SetCursorPos(cx, cy);
        var inputs = new INPUT[2];
        inputs[0].type = INPUT_MOUSE;
        inputs[0].u.mi.dwFlags = 0x0002; // MOUSEEVENTF_LEFTDOWN
        inputs[1].type = INPUT_MOUSE;
        inputs[1].u.mi.dwFlags = 0x0004; // MOUSEEVENTF_LEFTUP
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        return sent == 2;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    public struct WIN_POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(WIN_POINT pt);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out WIN_POINT lpPoint);

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    public static void SendMouseMove(int screenX, int screenY)
    {
        int sw = Math.Max(2, GetSystemMetrics(0));
        int sh = Math.Max(2, GetSystemMetrics(1));
        int absX = (int)Math.Round(screenX * 65535.0 / (sw - 1));
        int absY = (int)Math.Round(screenY * 65535.0 / (sh - 1));
        SetCursorPos(screenX, screenY);
        var move = new INPUT { type = INPUT_MOUSE };
        move.u.mi.dx = absX;
        move.u.mi.dy = absY;
        move.u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE;
        SendInput(1, new[] { move }, Marshal.SizeOf(typeof(INPUT)));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    public static bool SetSaveDialogFileName(IntPtr dlgHwnd, string fileName)
    {
        if (dlgHwnd == IntPtr.Zero) return false;
        IntPtr editById = IntPtr.Zero;
        IntPtr firstEdit = IntPtr.Zero;
        EnumChildWindows(dlgHwnd, (child, _) =>
        {
            var cls = new StringBuilder(64);
            GetClassName(child, cls, cls.Capacity);
            if (string.Equals(cls.ToString(), "Edit", StringComparison.OrdinalIgnoreCase))
            {
                if (firstEdit == IntPtr.Zero && IsWindowVisible(child)) firstEdit = child;
                if (GetDlgCtrlID(child) == 1001)
                {
                    editById = child;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        IntPtr target = editById != IntPtr.Zero ? editById : firstEdit;
        if (target == IntPtr.Zero) return false;
        IntPtr res;
        // WM_SETTEXT = 0x000C, SMTO_ABORTIFHUNG = 0x0002
        IntPtr ok = SendMessageTimeout(target, 0x000C, IntPtr.Zero, fileName, 0x0002, 3000, out res);
        return ok != IntPtr.Zero;
    }

    public static string[] GetDialogChildTexts(IntPtr dlgHwnd)
    {
        var texts = new List<string>();
        if (dlgHwnd == IntPtr.Zero) return texts.ToArray();
        EnumChildWindows(dlgHwnd, (child, _) =>
        {
            var cls = new StringBuilder(128);
            GetClassName(child, cls, cls.Capacity);
            if (!string.Equals(cls.ToString(), "Button", StringComparison.OrdinalIgnoreCase))
            {
                string t = GetControlTextLong(child).Trim();
                if (!string.IsNullOrEmpty(t))
                {
                    texts.Add(t);
                }
            }
            return true;
        }, IntPtr.Zero);
        return texts.ToArray();
    }

    public static string DescribeVisibleWindows(int pid)
    {
        var sb = new StringBuilder();
        foreach (var w in GetVisibleWindowsForProcess(pid))
        {
            if (sb.Length > 0) sb.Append(" | ");
            sb.Append("hwnd=0x");
            sb.Append(w.Hwnd.ToInt64().ToString("X"));
            sb.Append(" class='");
            sb.Append(w.ClassName);
            sb.Append("' title='");
            sb.Append(w.Title);
            sb.Append("'");
            var childSb = new StringBuilder();
            EnumChildWindows(w.Hwnd, (child, _) =>
            {
                var cls = new StringBuilder(128);
                GetClassName(child, cls, cls.Capacity);
                int id = GetDlgCtrlID(child);
                string t = GetControlTextLong(child).Replace("\r", "\\r").Replace("\n", "\\n").Trim();
                if (childSb.Length > 0) childSb.Append("; ");
                childSb.Append(cls.ToString());
                childSb.Append("#");
                childSb.Append(id);
                childSb.Append("='");
                childSb.Append(t.Length > 120 ? t.Substring(0, 120) + "..." : t);
                childSb.Append("'");
                return true;
            }, IntPtr.Zero);
            if (childSb.Length > 0)
            {
                sb.Append(" children=[");
                sb.Append(childSb.ToString());
                sb.Append("]");
            }
        }
        return sb.Length > 0 ? sb.ToString() : "(no visible windows)";
    }

    public static bool DismissMessageBox(IntPtr dlgHwnd)
    {
        if (dlgHwnd == IntPtr.Zero) return false;
        IntPtr firstButton = IntPtr.Zero;
        EnumChildWindows(dlgHwnd, (child, _) =>
        {
            var cls = new StringBuilder(128);
            GetClassName(child, cls, cls.Capacity);
            if (string.Equals(cls.ToString(), "Button", StringComparison.OrdinalIgnoreCase))
            {
                firstButton = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        if (firstButton != IntPtr.Zero)
        {
            PostMessage(firstButton, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            return true;
        }
        PostMessage(dlgHwnd, WM_COMMAND, (IntPtr)IDOK, GetDlgItem(dlgHwnd, IDOK));
        PostMessage(dlgHwnd, WM_COMMAND, (IntPtr)IDCANCEL, GetDlgItem(dlgHwnd, IDCANCEL));
        PostMessage(dlgHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        return false;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct SCROLLINFO
    {
        public uint cbSize;
        public uint fMask;
        public int nMin;
        public int nMax;
        public uint nPage;
        public int nPos;
        public int nTrackPos;
    }

    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(IntPtr hwnd, int nBar, ref SCROLLINFO lpsi);

    public static bool GetHorizontalScrollInfo(IntPtr hWnd, out int nPos, out int nMax, out uint nPage)
    {
        var si = new SCROLLINFO();
        si.cbSize = (uint)Marshal.SizeOf(typeof(SCROLLINFO));
        si.fMask = 0x1 | 0x2 | 0x4; // SIF_RANGE | SIF_PAGE | SIF_POS
        bool ok = GetScrollInfo(hWnd, 0, ref si); // SB_HORZ = 0
        nPos = si.nPos;
        nMax = si.nMax;
        nPage = si.nPage;
        return ok;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;

    public static void SendMouseShiftWheel(int screenX, int screenY, int wheelDelta)
    {
        SetCursorPos(screenX, screenY);
        Thread.Sleep(50);
        var shiftDown = new[] { MakeKeyInput(VK_SHIFT, false) };
        SendInput(1, shiftDown, Marshal.SizeOf(typeof(INPUT)));
        Thread.Sleep(40);
        try
        {
            var wheel = new INPUT();
            wheel.type = INPUT_MOUSE;
            wheel.u.mi.mouseData = unchecked((uint)wheelDelta);
            wheel.u.mi.dwFlags = MOUSEEVENTF_WHEEL;
            uint sent = SendInput(1, new[] { wheel }, Marshal.SizeOf(typeof(INPUT)));
            if (sent != 1)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for Shift+Wheel");
            }
            Thread.Sleep(40);
        }
        finally
        {
            var shiftUp = new[] { MakeKeyInput(VK_SHIFT, true) };
            SendInput(1, shiftUp, Marshal.SizeOf(typeof(INPUT)));
        }
    }

    public static void SendMouseHWheel(int screenX, int screenY, int wheelDelta)
    {
        SetCursorPos(screenX, screenY);
        Thread.Sleep(50);
        var hwheel = new INPUT();
        hwheel.type = INPUT_MOUSE;
        hwheel.u.mi.mouseData = unchecked((uint)wheelDelta);
        hwheel.u.mi.dwFlags = MOUSEEVENTF_HWHEEL;
        uint sent = SendInput(1, new[] { hwheel }, Marshal.SizeOf(typeof(INPUT)));
        if (sent != 1)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for HWHEEL");
        }
        Thread.Sleep(40);
    }

    /// <summary>MOUSEEVENTF flags in turn at the place of the pointer: 0x2 and 0x4 for the left button, 0x8 and 0x10 for the right one, 0x800 for the wheel.</summary>
    public static void SendMouse(int wheelDelta, params uint[] flags)
    {
        var inputs = new INPUT[flags.Length];
        for (int i = 0; i < flags.Length; i++)
        {
            inputs[i].type = INPUT_MOUSE;
            inputs[i].u.mi.mouseData = unchecked((uint)wheelDelta);
            inputs[i].u.mi.dwFlags = flags[i];
        }
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT))) != inputs.Length)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed for the mouse");
        }
        Thread.Sleep(40);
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
if (-not $PseudoLocaleOnly) {
    if (-not $OnlySession -and -not (Test-Path $PortraitSourcePath)) {
        throw "Portrait source image not found: $PortraitSourcePath"
    }
}

$ffmpegCmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
if (-not $ffmpegCmd) {
    throw "ffmpeg.exe was not found on PATH; cannot generate synthetic UIA test video."
}
$pythonCmd = Get-Command python -ErrorAction SilentlyContinue
if (-not $pythonCmd) {
    throw "python.exe was not found on PATH; cannot inspect SQLite playlist.db."
}

$script:selectedSessionRan = $false
function Test-SessionSelected([string]$Id) {
    if ($OnlySession -and $OnlySession -ne $Id) { return $false }
    $script:selectedSessionRan = $true
    return $true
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

function Wait-UntilReady([System.Diagnostics.Process]$Proc, [string]$ProfileDir, [int]$TimeoutSeconds = 60, [int]$MinReadyCount = 1) {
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
                    $ready = ([regex]::Matches($txt, 'MainForm ready')).Count -ge $MinReadyCount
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
            [System.Windows.Automation.TreeScope]::Children,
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

$script:RequiredMainCoreFocusableNames = @(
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

$script:RequiredMainMenuFocusableNames = @(
    'File',
    'Playback',
    'View',
    'Tools',
    'Help',
    'Clear playlist filter'
)

function Get-MainWindowAudit {
    param(
        [System.Windows.Automation.AutomationElement]$MainEl,
        [System.Windows.Automation.TreeWalker]$Walker,
        [object[]]$InteractiveTypes,
        [string]$SessionLabel,
        [int]$ExpectedExcludedCount = 4,
        [switch]$MatchSeekBySliderRole
    )
    $all = $MainEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $checked = 0
    $unnamed = New-Object System.Collections.Generic.List[string]
    $summary = New-Object System.Collections.Generic.List[string]
    $excluded = New-Object System.Collections.Generic.List[string]
    $countedElements = New-Object System.Collections.Generic.List[object]
    $byName = @{}
    $seekFound = $false
    $seekPatterns = ''
    foreach ($el in $all) {
        $ct = $el.Current.ControlType
        if ($InteractiveTypes -notcontains $ct) { continue }
        $parent = $null
        try { $parent = $Walker.GetParent($el) } catch { }
        if ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar) {
            continue
        }
        $name = [string]$el.Current.Name
        if ([string]::IsNullOrWhiteSpace($name)) {
            $unnamed.Add("$($ct.ProgrammaticName) (AutomationId=$($el.Current.AutomationId), Class=$($el.Current.ClassName))")
            continue
        }
        # Exclude non-focusable structural/internal Win32 sub-controls from the focusable count,
        # while still asserting above that each is named and confirming IsKeyboardFocusable=False.
        # In particular, Win32 msctls_trackbar32 exposes 1 page-step Button at 0/max ("Large increase"
        # or "Large decrease") and 2 mid-track, which otherwise shifts the count between 22 and 23.
        $excludeReason = $null
        if ($ct -eq [System.Windows.Automation.ControlType]::MenuBar) {
            $excludeReason = 'MenuBar container cannot take focus; child MenuItems take focus'
        }
        elseif ($ct -eq [System.Windows.Automation.ControlType]::Button -and $parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::Slider) {
            $excludeReason = 'internal Slider trackbar page-step button cannot take focus'
        }
        elseif ($ct -eq [System.Windows.Automation.ControlType]::Button -and $parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ComboBox) {
            $excludeReason = 'internal ComboBox dropdown trigger button cannot take focus'
        }
        if ($excludeReason) {
            if ($el.Current.IsKeyboardFocusable) {
                throw "[$SessionLabel] Excluded control '$name' [$($ct.ProgrammaticName)] reported IsKeyboardFocusable=True; remove from exclusion list."
            }
            $parentName = ''
            if ($parent) {
                try { $parentName = [string]$parent.Current.Name } catch { }
            }
            $parentTag = if (-not [string]::IsNullOrWhiteSpace($parentName)) { " [parent='$parentName']" } else { '' }
            $excluded.Add("$name [$($ct.ProgrammaticName)]$parentTag ($excludeReason)")
            continue
        }
        $checked++
        $isMenuStripItem = ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuBar -and
            ($ct -eq [System.Windows.Automation.ControlType]::MenuItem -or $ct -eq [System.Windows.Automation.ControlType]::Button))
        $summary.Add("$name [$($ct.ProgrammaticName), En=$($el.Current.IsEnabled), KF=$($el.Current.IsKeyboardFocusable)]")
        $countedElements.Add([pscustomobject]@{
            Element         = $el
            Name            = $name
            ControlType     = $ct.ProgrammaticName
            IsMenuStripItem = $isMenuStripItem
        })
        if (-not $byName.ContainsKey($name)) {
            $byName[$name] = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        }
        $byName[$name].Add($el)
        $isSeekCandidate = if ($MatchSeekBySliderRole) {
            $ct -eq [System.Windows.Automation.ControlType]::Slider -and ($el.GetSupportedPatterns() | Where-Object { $_.Id -eq [System.Windows.Automation.ValuePattern]::Pattern.Id })
        } else {
            $name -eq 'Seek'
        }
        if ($isSeekCandidate) {
            if ($ct -ne [System.Windows.Automation.ControlType]::Slider) {
                throw "[$SessionLabel] Seek control has ControlType $($ct.ProgrammaticName), expected ControlType.Slider."
            }
            $pats = $el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }
            $seekPatterns = $pats -join ','
            $hasVal = $el.GetSupportedPatterns() | Where-Object { $_.Id -eq [System.Windows.Automation.ValuePattern]::Pattern.Id }
            if (-not $hasVal) {
                throw "[$SessionLabel] Seek Slider does not expose ValuePattern (supported: $seekPatterns)."
            }
            $seekFound = $true
        }
    }
    $countedNames = @($countedElements | ForEach-Object { $_.Name })
    $sortedExcluded = @($excluded | Sort-Object)
    Write-UiaLog "[$SessionLabel] Counted focusable controls ($checked): $($countedNames -join ', ')"
    Write-UiaLog "[$SessionLabel] Excluded non-focusable controls ($($sortedExcluded.Count)): $($sortedExcluded -join '; ')"
    $expectedCount = $script:RequiredMainCoreFocusableNames.Count + $script:RequiredMainMenuFocusableNames.Count
    if ($checked -ne $expectedCount) {
        throw "[$SessionLabel] Expected exact $expectedCount focusable UIA interactive controls on MainForm, found $checked. Discovered: $($summary -join '; ')"
    }
    if ($ExpectedExcludedCount -ge 0 -and $sortedExcluded.Count -ne $ExpectedExcludedCount) {
        throw "[$SessionLabel] Expected exact $ExpectedExcludedCount excluded non-focusable UIA controls on MainForm, found $($sortedExcluded.Count). Excluded: $($sortedExcluded -join '; ')"
    }
    if ($unnamed.Count -gt 0) {
        throw "[$SessionLabel] Found $($unnamed.Count) unnamed UIA interactive control(s): $($unnamed -join '; ')"
    }
    if (-not $seekFound) {
        throw "[$SessionLabel] Could not find UIA Seek Slider control."
    }
    return [pscustomobject]@{
        Checked       = $checked
        ExcludedCount = $excluded.Count
        Unnamed       = $unnamed.Count
        ByName        = $byName
        Elements      = $countedElements
        Summary       = $summary
        SeekFound     = $seekFound
        SeekPatterns  = $seekPatterns
    }
}

function Assert-MainWindowFocusAll {
    param(
        [IntPtr]$WindowHwnd,
        [int]$ProcessId,
        [System.Windows.Automation.TreeWalker]$Walker,
        [hashtable]$ByName,
        [System.Collections.Generic.List[string]]$Summary,
        [System.Collections.Generic.List[object]]$Elements,
        [string]$SessionLabel
    )
    $allTargets = @($script:RequiredMainCoreFocusableNames) + @($script:RequiredMainMenuFocusableNames)
    foreach ($reqName in $allTargets) {
        $lookupNames = if ($reqName -eq 'Play') { @('Play', 'Pause') } elseif ($reqName -eq 'Mute') { @('Mute', 'Unmute') } else { @($reqName) }
        $found = $false
        foreach ($cand in $lookupNames) {
            if ($ByName.ContainsKey($cand)) {
                $targetEl = $ByName[$cand] | Where-Object { $_.Current.IsEnabled -and $_.Current.IsKeyboardFocusable } | Select-Object -First 1
                if ($targetEl) { $found = $true; break }
            }
        }
        if (-not $found) {
            throw "[$SessionLabel] Required UIA control '$reqName' missing, disabled, or not keyboard focusable. Discovered: $($Summary -join '; ')"
        }
    }

    # Test every single counted control (non-menu HWND controls first, then MenuBar strip items).
    $ordered = @($Elements | Where-Object { -not $_.IsMenuStripItem }) + @($Elements | Where-Object { $_.IsMenuStripItem })
    $verified = 0
    foreach ($entry in $ordered) {
        $targetEl = $entry.Element
        $effName = $entry.Name
        $isMenuStripItem = [bool]$entry.IsMenuStripItem
        if (-not $targetEl.Current.IsEnabled -or -not $targetEl.Current.IsKeyboardFocusable) {
            throw "[$SessionLabel] Counted control '$effName' [$($entry.ControlType)] is disabled or not keyboard focusable."
        }
        if ($isMenuStripItem -and $targetEl.Current.HasKeyboardFocus) {
            throw "[$SessionLabel] MenuBar item '$effName' already reported HasKeyboardFocus=True before SetFocus()."
        }
        [void][UiaWin32Helper]::SetForegroundWindow($WindowHwnd)
        $targetEl.SetFocus()
        $deadline = (Get-Date).AddMilliseconds(2000)
        $landed = $false
        while ((Get-Date) -lt $deadline) {
            $sub = Test-FocusInSubtree -Target $targetEl -ControlWalker $Walker -ProcessId $ProcessId -ExpectedName $effName
            if ($sub) {
                $landed = $true
                break
            }
            if ($isMenuStripItem) {
                try {
                    $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
                    if ($cur -and $cur.Current.ProcessId -eq $ProcessId -and
                        $cur.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuBar -and
                        $targetEl.Current.HasKeyboardFocus) {
                        $landed = $true
                        break
                    }
                }
                catch { }
            }
            Start-Sleep -Milliseconds 25
        }
        if (-not $landed) {
            $actualDesc = '<null>'
            $hasKf = $false
            try { $hasKf = $targetEl.Current.HasKeyboardFocus } catch { }
            try {
                $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
                if ($cur) { $actualDesc = "$($cur.Current.Name) [$($cur.Current.ControlType.ProgrammaticName)]" }
            }
            catch { }
            throw "[$SessionLabel] Focus did not land on counted control '$effName' (HasKeyboardFocus=$hasKf, FocusedElement=$actualDesc)."
        }
        $verified++
    }
    # Leave menu mode cleanly after testing MenuBar items.
    [void][UiaWin32Helper]::SetForegroundWindow($WindowHwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 50
    return [pscustomobject]@{
        Verified = $verified
        Total    = $ordered.Count
    }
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

function Get-ElapsedSecondsFromUi {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $elapsedCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'Elapsed time')
    $durCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'Total duration')
    $elapsedEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $elapsedCond)
    $durEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $durCond)
    $elText = ''
    $durText = ''
    if ($elapsedEl) {
        $hwnd = [IntPtr]$elapsedEl.Current.NativeWindowHandle
        if ($hwnd -ne [IntPtr]::Zero) { $elText = [UiaWin32Helper]::GetControlText($hwnd).Trim() }
    }
    if ($durEl) {
        $hwnd = [IntPtr]$durEl.Current.NativeWindowHandle
        if ($hwnd -ne [IntPtr]::Zero) { $durText = [UiaWin32Helper]::GetControlText($hwnd).Trim() }
    }
    $elSec = Convert-ClockToSeconds $elText
    $durSec = Convert-ClockToSeconds $durText
    if ($elSec -ge 0 -and $durSec -ge 0) {
        return [pscustomobject]@{
            Elapsed  = $elSec
            Duration = $durSec
            Raw      = "$elText / $durText"
        }
    }
    return [pscustomobject]@{ Elapsed = -1; Duration = -1; Raw = "el='$elText' dur='$durText'" }
}

# The clip plays when its clock runs. On a busy computer that can take longer than a fixed pause, and a key that needs a
# video does nothing before.
function Wait-UntilClipPlays {
    param([System.Windows.Automation.AutomationElement]$MainEl, [string]$Context)
    $clock = $null
    $dl = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $dl) {
        $clock = Get-ElapsedSecondsFromUi -MainEl $MainEl
        if ($clock.Elapsed -ge 1 -and $clock.Duration -gt 0) { return }
        Start-Sleep -Milliseconds 50
    }
    throw "[$Context] The clip does not play (clock: $($clock.Raw), status: [$((Get-StatusBarTexts -MainEl $MainEl) -join ' || ')])."
}

function Get-StatusBarTexts {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $sbCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::StatusBar)
    $sb = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $sbCond)
    if (-not $sb) {
        $sb = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $sbCond)
    }
    if (-not $sb) { return @() }
    $txtCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $texts = New-Object System.Collections.Generic.List[string]
    foreach ($ch in $sb.FindAll([System.Windows.Automation.TreeScope]::Descendants, $txtCond)) {
        try {
            $n = [string]$ch.Current.Name
            if (-not [string]::IsNullOrWhiteSpace($n)) { $texts.Add($n.Trim()) }
        }
        catch { }
    }
    return @($texts)
}

function Wait-StatusBarContains {
    param(
        [System.Windows.Automation.AutomationElement]$MainEl,
        [string]$Substring,
        [int]$TimeoutMs = 5000,
        [string]$Context = ''
    )
    $dl = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    $last = ''
    while ([DateTime]::UtcNow -lt $dl) {
        $items = Get-StatusBarTexts -MainEl $MainEl
        $last = $items -join ' || '
        foreach ($it in $items) {
            if ($it.IndexOf($Substring, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                return $it
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for status bar to contain '$Substring' ($Context). Last status texts: [$last]"
}

function Assert-MenuItemFocused {
    param(
        [System.Windows.Automation.AutomationElement]$TargetEl,
        [string]$ExpectedName,
        [int]$ProcessId,
        [string]$SessionLabel,
        [string]$ActionLabel
    )
    $hasKf = $false
    try { $hasKf = [bool]$TargetEl.Current.HasKeyboardFocus } catch { }
    $focusedDesc = '<null>'
    $focusedName = ''
    $focusedIsMenuItem = $false
    try {
        $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
        if ($cur) {
            $focusedDesc = "pid=$($cur.Current.ProcessId) name='$($cur.Current.Name)' type=$($cur.Current.ControlType.ProgrammaticName)"
            if ($cur.Current.ProcessId -eq $ProcessId -and $cur.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem) {
                $focusedIsMenuItem = $true
                $focusedName = [string]$cur.Current.Name
            }
        }
    }
    catch { }
    if (-not $hasKf) {
        throw "[$SessionLabel] Expected menu item '$ExpectedName' to have HasKeyboardFocus=True before $ActionLabel, but HasKeyboardFocus=False (FocusedElement=$focusedDesc)."
    }
    if ($focusedIsMenuItem -and $focusedName -ne $ExpectedName) {
        throw "[$SessionLabel] Focused menu item mismatch before ${ActionLabel}: expected '$ExpectedName', got '$focusedName' ($focusedDesc)."
    }
    Write-UiaLog "[$SessionLabel] Confirmed focused menu item '$ExpectedName' before $ActionLabel"
}

function Test-PlaybackSubmenuByKeyboard {
    param(
        [IntPtr]$Hwnd,
        [int]$PidVal,
        [System.Windows.Automation.AutomationElement]$MainEl,
        [string]$SubmenuName,
        [string[]]$ExpectedChildNames,
        [string[]]$ExpectedDisabledChildNames = @(),
        [string]$SessionLabel
    )
    [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 60
    [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> Playback menu

    $pbPopup = $null
    $dl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dl) {
        $popups = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null
        $pbPopup = $popups | Where-Object { $_.Names -contains $SubmenuName } | Select-Object -First 1
        if ($pbPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $pbPopup) {
        throw "[$SessionLabel] Alt+P did not open Playback dropdown containing '$SubmenuName'."
    }

    $targetIdx = -1
    for ($i = 0; $i -lt $pbPopup.Names.Count; $i++) {
        if ($pbPopup.Names[$i] -eq $SubmenuName) { $targetIdx = $i; break }
    }
    for ($k = 0; $k -lt 30; $k++) {
        if ($pbPopup.Elements[$targetIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $pbPopup.Elements[$targetIdx] -ExpectedName $SubmenuName -ProcessId $PidVal -SessionLabel $SessionLabel -ActionLabel 'Right arrow'
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT

    $exclude = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$exclude.Add($pbPopup.Hwnd)
    $subPopup = $null
    $subDl = [DateTime]::UtcNow.AddSeconds(5)
    $allExpectedChildren = @($ExpectedChildNames) + @($ExpectedDisabledChildNames)
    while ([DateTime]::UtcNow -lt $subDl) {
        $popups = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $exclude)
        $subPopup = $popups | Where-Object {
            $nList = $_.Names
            @($allExpectedChildren | Where-Object { $nList -contains $_ }).Count -gt 0
        } | Select-Object -First 1
        if ($subPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $subPopup) {
        $allWins = @([UiaWin32Helper]::GetVisibleWindowsForProcess($PidVal) | ForEach-Object { "$($_.Hwnd):$($_.ClassName):'$($_.Title)'" })
        $allPops = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null | ForEach-Object { "$($_.Hwnd):[$($_.Names -join ',')]" })
        $fg = [UiaWin32Helper]::GetForegroundWindow()
        throw "[$SessionLabel] Right arrow on 'Playback > $SubmenuName' did not open submenu (fg=$fg, main=$Hwnd, pb=$($pbPopup.Hwnd), wins=[$($allWins -join '; ')], popups=[$($allPops -join '; ')])."
    }

    foreach ($child in $ExpectedChildNames) {
        $cIdx = -1
        for ($i = 0; $i -lt $subPopup.Names.Count; $i++) {
            if ($subPopup.Names[$i] -eq $child) { $cIdx = $i; break }
        }
        if ($cIdx -lt 0) {
            throw "[$SessionLabel] Submenu item 'Playback > $SubmenuName > $child' missing (found: $($subPopup.Names -join ', '))."
        }
        $cEl = $subPopup.Elements[$cIdx]
        if (-not $cEl.Current.IsEnabled -or -not $cEl.Current.IsKeyboardFocusable) {
            throw "[$SessionLabel] Submenu item 'Playback > $SubmenuName > $child' is disabled or not keyboard focusable."
        }
    }
    foreach ($child in $ExpectedDisabledChildNames) {
        $cIdx = -1
        for ($i = 0; $i -lt $subPopup.Names.Count; $i++) {
            if ($subPopup.Names[$i] -eq $child) { $cIdx = $i; break }
        }
        if ($cIdx -lt 0) {
            throw "[$SessionLabel] Expected disabled submenu item 'Playback > $SubmenuName > $child' missing (found: $($subPopup.Names -join ', '))."
        }
        if ($subPopup.Elements[$cIdx].Current.IsEnabled) {
            throw "[$SessionLabel] Submenu item 'Playback > $SubmenuName > $child' should be disabled in this state."
        }
    }
    Write-UiaLog "[$SessionLabel] Verified submenu 'Playback > $SubmenuName' via keyboard ($($ExpectedChildNames.Count) enabled: $($ExpectedChildNames -join ', '); $($ExpectedDisabledChildNames.Count) disabled: $($ExpectedDisabledChildNames -join ', '))"

    [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 40
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 60
}

function Get-PlaylistColumnHeaderNames {
    param([System.Windows.Automation.AutomationElement]$MainEl)
    $nameCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty,
        'Playlist')
    $listTypes = @(
        [System.Windows.Automation.ControlType]::Table,
        [System.Windows.Automation.ControlType]::DataGrid,
        [System.Windows.Automation.ControlType]::List
    )
    $listEl = $null
    foreach ($cand in $MainEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, $nameCond)) {
        if ($listTypes -contains $cand.Current.ControlType) {
            $listEl = $cand
            break
        }
    }
    if (-not $listEl) {
        throw "Could not find 'Playlist' Table/DataGrid/List element in UIA tree."
    }
    $tablePat = $null
    if (-not $listEl.TryGetCurrentPattern([System.Windows.Automation.TablePattern]::Pattern, [ref]$tablePat)) {
        throw "Playlist element does not support UIA TablePattern."
    }
    $items = @($tablePat.Current.GetColumnHeaders())
    if ($items.Count -lt 4) {
        throw "Expected at least 4 column headers from Playlist TablePattern, found $($items.Count)."
    }
    $ordered = $items | ForEach-Object {
        $rect = $_.Current.BoundingRectangle
        [pscustomobject]@{
            Name = [string]$_.Current.Name
            Left = $rect.Left
            Width = $rect.Width
        }
    }
    for ($i = 1; $i -lt 4; $i++) {
        $hasValidLeft = (-not [double]::IsInfinity($ordered[$i].Left)) -and (-not [double]::IsInfinity($ordered[$i - 1].Left))
        if ($hasValidLeft -and $ordered[$i].Width -gt 0 -and $ordered[$i - 1].Width -gt 0 -and $ordered[$i].Left -le $ordered[$i - 1].Left) {
            throw "Playlist header bounding rectangles are not strictly increasing at index $i ('$($ordered[$i - 1].Name)' Left=$($ordered[$i - 1].Left), '$($ordered[$i].Name)' Left=$($ordered[$i].Left))."
        }
    }
    return @($ordered | ForEach-Object { $_.Name })
}

function Get-PopupMenuItems {
    param([IntPtr]$MainHwnd, [int]$ProcessId, [System.Collections.Generic.HashSet[IntPtr]]$ExcludeHwnds)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::MenuItem)
    $list = New-Object System.Collections.Generic.List[object]
    foreach ($win in [UiaWin32Helper]::GetVisibleWindowsForProcess($ProcessId)) {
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

# Goes down an open menu until the item has the focus, as a screen reader reads it, and gives its name.
function Move-ToMenuItem {
    param([IntPtr]$MainHwnd, [int]$ProcessId, [string]$Pattern, [string]$SessionLabel)
    $open = @()
    $popup = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline -and -not $popup) {
        $open = @(Get-PopupMenuItems -MainHwnd $MainHwnd -ProcessId $ProcessId -ExcludeHwnds $null)
        $popup = $open | Where-Object { @($_.Names -match $Pattern).Count -gt 0 } | Select-Object -First 1
        if (-not $popup) { Start-Sleep -Milliseconds 80 }
    }
    if (-not $popup) { throw "[$SessionLabel] No open menu has '$Pattern' (open: $(($open | ForEach-Object { $_.Names -join ', ' }) -join ' | '))." }
    $item = $popup.Elements | Where-Object { $_.Current.Name -match $Pattern } | Select-Object -First 1
    for ($k = 0; $k -lt 40 -and -not $item.Current.HasKeyboardFocus; $k++) {
        [UiaWin32Helper]::SendKey(0x28) # Down
        Start-Sleep -Milliseconds 60
    }
    $name = [string]$item.Current.Name
    Assert-MenuItemFocused -TargetEl $item -ExpectedName $name -ProcessId $ProcessId -SessionLabel $SessionLabel -ActionLabel 'the next key'
    return $name
}

function Test-IsPseudoLocalized {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return $false }
    if (-not $Text.StartsWith('[') -or -not $Text.EndsWith(']')) { return $false }
    return [regex]::IsMatch($Text, '[\u00C0-\u024F]')
}

function Remove-SingleMnemonic {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    $sentinel = [string][char]1
    return ([regex]::Replace($Text.Replace('&&', $sentinel), '&(.)', '$1')).Replace($sentinel, '&')
}

function Test-NoCaptionClipping {
    param(
        [System.Windows.Automation.AutomationElement]$RootEl,
        [System.Windows.Automation.TreeWalker]$Walker,
        [string]$ContextLabel,
        [double]$FontSizePt = 9.0
    )
    $font = New-Object System.Drawing.Font('Segoe UI', [float]$FontSizePt)
    $clipped = New-Object System.Collections.Generic.List[string]
    try {
        $all = $RootEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $flags = [System.Windows.Forms.TextFormatFlags]::SingleLine -bor [System.Windows.Forms.TextFormatFlags]::NoPrefix
        foreach ($el in $all) {
            $ct = $el.Current.ControlType
            if ($ct -notin @(
                [System.Windows.Automation.ControlType]::Button,
                [System.Windows.Automation.ControlType]::CheckBox,
                [System.Windows.Automation.ControlType]::Text,
                [System.Windows.Automation.ControlType]::Group
            )) { continue }
            $parent = $null
            try { $parent = $Walker.GetParent($el) } catch { }
            if ($parent -and $parent.Current.ControlType -in @([System.Windows.Automation.ControlType]::Slider, [System.Windows.Automation.ControlType]::ComboBox, [System.Windows.Automation.ControlType]::ScrollBar)) {
                continue
            }
            $hwnd = [IntPtr]$el.Current.NativeWindowHandle
            if ($hwnd -eq [IntPtr]::Zero) { continue }
            $rawText = [UiaWin32Helper]::GetControlText($hwnd)
            $caption = Remove-SingleMnemonic $rawText
            if ([string]::IsNullOrWhiteSpace($caption)) { continue }
            $rect = $el.Current.BoundingRectangle
            if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { continue }
            $sz = [System.Windows.Forms.TextRenderer]::MeasureText($caption, $font, [System.Drawing.Size]::Empty, $flags)
            # A text on several lines has to fit into its height at its width.
            if ($ct -eq [System.Windows.Automation.ControlType]::Text -and $rect.Height -gt 1.5 * $sz.Height) {
                $wrapFlags = [System.Windows.Forms.TextFormatFlags]::WordBreak -bor [System.Windows.Forms.TextFormatFlags]::NoPrefix
                $wrapped = [System.Windows.Forms.TextRenderer]::MeasureText($caption, $font, (New-Object System.Drawing.Size ([int]$rect.Width), ([int]::MaxValue)), $wrapFlags)
                if ($wrapped.Width -gt $rect.Width + 2 -or $wrapped.Height -gt $rect.Height + 2) {
                    $clipped.Add("$ContextLabel::$($ct.ProgrammaticName) '$caption' ($($wrapped.Width)x$($wrapped.Height)px > $([int]$rect.Width)x$([int]$rect.Height)px)")
                }
                continue
            }
            # CheckBox adds ~20 px glyph; Button has horizontal padding; Group has border margins
            $availW = [double]$rect.Width
            if ($ct -eq [System.Windows.Automation.ControlType]::CheckBox) { $availW -= 16 }
            if ($sz.Width -gt ($availW + 2)) {
                $clipped.Add("$ContextLabel::$($ct.ProgrammaticName) '$caption' ($($sz.Width)px > $([int]$availW)px)")
            }
        }
    }
    finally {
        $font.Dispose()
    }
    return $clipped
}

function Invoke-TextSize150PseudoSession {
    param(
        [string]$PseudoExe,
        [string]$WorkRoot,
        [object[]]$InteractiveTypes,
        [System.Windows.Automation.TreeWalker]$Walker,
        [System.Collections.Generic.List[System.Diagnostics.Process]]$SpawnedProcs
    )
    $resolvedPseudo = (Resolve-Path -LiteralPath $PseudoExe).Path
    $ffmpegCmdLocal = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if (-not $ffmpegCmdLocal) { throw "[S5h] ffmpeg.exe not found on PATH." }
    $pythonCmdLocal = Get-Command python -ErrorAction SilentlyContinue
    if (-not $pythonCmdLocal) { throw "[S5h] python.exe not found on PATH." }

    $s5hProfile = Join-Path $WorkRoot 's5h_text150_profile'
    $s5hMedia = Join-Path $WorkRoot 's5h_text150_media'
    New-Item -ItemType Directory -Force -Path $s5hProfile, $s5hMedia | Out-Null
    $s5hClip = Join-Path $s5hMedia 's5_text150_clip.mp4'
    & $ffmpegCmdLocal.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=128x96:rate=5:duration=2' -c:v libx264 -preset ultrafast -pix_fmt yuv420p $s5hClip
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s5hClip)) {
        throw "[S5h] Failed to generate clip."
    }

    $s5hSettingsPath = Join-Path $s5hProfile 'settings.json'
    [System.IO.File]::WriteAllText($s5hSettingsPath, '{"SettingsVersion":"11","PlayOnAdd":false,"ResumePlayback":false}', (New-Object System.Text.UTF8Encoding($false)))

    # Seed launch #0 to create schema playlist.db, then insert 1 clip.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5hProfile, 'Process')
    $pSeed = Start-Process -FilePath $resolvedPseudo -PassThru
    $SpawnedProcs.Add($pSeed)
    $hSeed = Wait-UntilReady -Proc $pSeed -ProfileDir $s5hProfile -TimeoutSeconds 60
    Close-Cleanly -Proc $pSeed -Hwnd $hSeed

    $s5hDb = Join-Path $s5hProfile 'playlist.db'
    $seedPy = "import os, sqlite3, sys; c=sqlite3.connect(sys.argv[1]); c.execute('INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (?,?,?,?,?,?,?,?,1);', (sys.argv[2], os.path.basename(sys.argv[2]), os.path.dirname(sys.argv[2]), 2000, '', '', '', '')); c.commit(); c.close()"
    $null = (& $pythonCmdLocal.Source -c $seedPy $s5hDb $s5hClip)
    if ($LASTEXITCODE -ne 0) { throw "[S5h] Failed to seed clip into playlist.db." }

    $getFirstRowH = {
        param($MainEl)
        $plEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Table)))
        if (-not $plEl) {
            $plEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataGrid)))
        }
        if (-not $plEl) { return 0.0 }
        $rowCond = New-Object System.Windows.Automation.OrCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        $row = $plEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $rowCond)
        if (-not $row) { return 0.0 }
        return [double]$row.Current.BoundingRectangle.Height
    }

    $s5hLog = Join-Path (Join-Path $s5hProfile 'Logs') 'app.log'
    if (Test-Path -LiteralPath $s5hLog) { Remove-Item -LiteralPath $s5hLog -Force }

    # Launch #1: measure baseline row height, select 150% via View > Text Size menu, close.
    $p1 = Start-Process -FilePath $resolvedPseudo -PassThru
    $SpawnedProcs.Add($p1)
    $h1 = Wait-UntilReady -Proc $p1 -ProfileDir $s5hProfile -TimeoutSeconds 60
    $m1 = Get-MainAutomationElement -Hwnd $h1 -ProcessId $p1.Id
    $dlH1 = [DateTime]::UtcNow.AddSeconds(10)
    $rowH100 = 0.0
    while ([DateTime]::UtcNow -lt $dlH1) {
        $rowH100 = & $getFirstRowH $m1
        if ($rowH100 -gt 0) { break }
        Start-Sleep -Milliseconds 150
    }
    if ($rowH100 -le 0) { throw "[S5h] Could not measure baseline playlist row height at 100%." }

    [void][UiaWin32Helper]::SetForegroundWindow($h1)
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendAltKey(0x56) # Alt+V -> View menu
    $viewPop = $null
    $dlV = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dlV) {
        $viewPop = Get-PopupMenuItems -MainHwnd $h1 -ProcessId $p1.Id -ExcludeHwnds $null | Select-Object -First 1
        if ($viewPop) { break }
        Start-Sleep -Milliseconds 80
    }
    if (-not $viewPop) { throw "[S5h] Alt+V did not open View menu." }
    # Text Size is the last item but one in the View menu (below Theme, above Show in Windows Media Controls).
    $tsIdx = $viewPop.Elements.Count - 2
    for ($k = 0; $k -lt 30; $k++) {
        if ($viewPop.Elements[$tsIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 40
    }
    [UiaWin32Helper]::SendKey(0x27) # Right -> Text Size submenu
    $excl = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$excl.Add($viewPop.Hwnd)
    $tsPop = $null
    $dlTs = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dlTs) {
        $tsPop = Get-PopupMenuItems -MainHwnd $h1 -ProcessId $p1.Id -ExcludeHwnds $excl |
            Where-Object { ($_.Names | Where-Object { $_ -like '*150%*' }).Count -gt 0 } |
            Select-Object -First 1
        if ($tsPop) { break }
        Start-Sleep -Milliseconds 80
    }
    if (-not $tsPop) { throw "[S5h] Text Size submenu did not expose 150% option." }
    $idx150 = -1
    for ($i = 0; $i -lt $tsPop.Names.Count; $i++) { if ($tsPop.Names[$i] -like '*150%*') { $idx150 = $i; break } }
    for ($k = 0; $k -lt 10; $k++) {
        if ($tsPop.Elements[$idx150].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 40
    }
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> select 150%
    [void](Wait-StatusBarContains -MainEl $m1 -Substring '150%' -TimeoutMs 8000 -Context 'S5h select 150%')
    Start-Sleep -Milliseconds 250
    Close-Cleanly -Proc $p1 -Hwnd $h1

    $s1 = Get-Content -LiteralPath $s5hSettingsPath -Raw | ConvertFrom-Json
    if ([int]$s1.TextSizePercent -ne 150) {
        throw "[S5h] Expected TextSizePercent=150 in settings.json after close, got $($s1.TextSizePercent)."
    }

    # Launch #2 (restart): verify 150% persisted, playlist row grew, and dialogs have 0 clipping/overlap at 150%.
    if (Test-Path -LiteralPath $s5hLog) { Remove-Item -LiteralPath $s5hLog -Force }
    $p2 = Start-Process -FilePath $resolvedPseudo -PassThru
    $SpawnedProcs.Add($p2)
    $h2 = Wait-UntilReady -Proc $p2 -ProfileDir $s5hProfile -TimeoutSeconds 60
    $m2 = Get-MainAutomationElement -Hwnd $h2 -ProcessId $p2.Id
    $dlH2 = [DateTime]::UtcNow.AddSeconds(10)
    $rowH150 = 0.0
    while ([DateTime]::UtcNow -lt $dlH2) {
        $rowH150 = & $getFirstRowH $m2
        if ($rowH150 -gt 0) { break }
        Start-Sleep -Milliseconds 150
    }
    if ($rowH150 -le $rowH100) {
        throw "[S5h] Expected playlist row height at 150% ($rowH150) > 100% ($rowH100) after restart."
    }

    # Picture & Sound (Ctrl+E) at 150%
    [void][UiaWin32Helper]::SetForegroundWindow($h2)
    [UiaWin32Helper]::SendCtrlKey(0x45)
    $picWin = $null
    $dlP = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlP) {
        $picWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p2.Id) | Where-Object { $_.Hwnd -ne $h2 -and (Test-IsPseudoLocalized $_.Title) } | Select-Object -First 1
        if ($picWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $picWin) { throw "[S5h] Ctrl+E did not open Picture & Sound at 150%." }
    $picEl = [System.Windows.Automation.AutomationElement]::FromHandle($picWin.Hwnd)
    $picClip = @(Test-NoCaptionClipping -RootEl $picEl -Walker $Walker -ContextLabel 'PicSound150' -FontSizePt 13.5)
    $dlgTypes = $InteractiveTypes + @([System.Windows.Automation.ControlType]::CheckBox)
    $picAll = $picEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $picLeaves = New-Object System.Collections.Generic.List[object]
    foreach ($el in $picAll) {
        $ct = $el.Current.ControlType
        if ($dlgTypes -notcontains $ct -or -not $el.Current.IsKeyboardFocusable) { continue }
        $par = $null; try { $par = $Walker.GetParent($el) } catch { }
        if ($par -and $par.Current.ControlType -in @([System.Windows.Automation.ControlType]::ScrollBar, [System.Windows.Automation.ControlType]::Slider, [System.Windows.Automation.ControlType]::ComboBox)) { continue }
        $picLeaves.Add($el)
    }
    $picOvl = 0
    $picOvlPairs = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $picLeaves.Count; $i++) {
        $ra = $picLeaves[$i].Current.BoundingRectangle
        if ($ra.IsEmpty) { continue }
        for ($j = $i + 1; $j -lt $picLeaves.Count; $j++) {
            $rb = $picLeaves[$j].Current.BoundingRectangle
            if ($rb.IsEmpty) { continue }
            $ix = [Math]::Min($ra.Right, $rb.Right) - [Math]::Max($ra.Left, $rb.Left)
            $iy = [Math]::Min($ra.Bottom, $rb.Bottom) - [Math]::Max($ra.Top, $rb.Top)
            if ($ix -gt 1 -and $iy -gt 1) {
                $picOvl++
                $picOvlPairs.Add("'$($picLeaves[$i].Current.Name)'[$($picLeaves[$i].Current.ControlType.ProgrammaticName) $ra] x '$($picLeaves[$j].Current.Name)'[$($picLeaves[$j].Current.ControlType.ProgrammaticName) $rb]")
            }
        }
    }
    if ($picClip.Count -gt 0 -or $picOvl -gt 0) {
        throw "[S5h] Picture & Sound @ 150% clipping/overlap: clipped=$($picClip -join '; ') overlapped=$picOvl pairs=$($picOvlPairs -join ' | ')"
    }
    [void][UiaWin32Helper]::SetForegroundWindow($picWin.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 150

    # Keyboard Shortcuts (F1) at 150%
    [void][UiaWin32Helper]::SetForegroundWindow($h2)
    [UiaWin32Helper]::SendKey(0x70)
    $scWin = $null
    $dlS = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlS) {
        $scWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p2.Id) | Where-Object { $_.Hwnd -ne $h2 -and $_.Hwnd -ne $picWin.Hwnd -and (Test-IsPseudoLocalized $_.Title) } | Select-Object -First 1
        if ($scWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $scWin) { throw "[S5h] F1 did not open Keyboard Shortcuts at 150%." }
    $scEl = [System.Windows.Automation.AutomationElement]::FromHandle($scWin.Hwnd)
    $scClip = @(Test-NoCaptionClipping -RootEl $scEl -Walker $Walker -ContextLabel 'Shortcuts150' -FontSizePt 13.5)
    if ($scClip.Count -gt 0) {
        throw "[S5h] Keyboard Shortcuts @ 150% clipping: $($scClip -join '; ')"
    }
    [void][UiaWin32Helper]::SetForegroundWindow($scWin.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 150

    # Load the seeded clip so Go to Time (Ctrl+G) is enabled, then audit Go to Time at 150%.
    $plCond5h = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $plEl5h = $m2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond5h)
    if (-not $plEl5h) {
        $plEl5h = $m2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Table)))
    }
    if (-not $plEl5h) { throw "[S5h] Could not find Playlist control before Ctrl+G." }
    $rowCond5h = New-Object System.Windows.Automation.OrCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    $firstRow5h = $plEl5h.FindFirst([System.Windows.Automation.TreeScope]::Children, $rowCond5h)
    if ($firstRow5h) {
        try { $firstRow5h.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() } catch { }
    }
    [void][UiaWin32Helper]::SetForegroundWindow($h2)
    $plEl5h.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> open s5_text150_clip.mp4
    $dlLoad = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlLoad) {
        $sb5h = New-Object System.Text.StringBuilder 512
        [void][UiaWin32Helper]::GetWindowText($h2, $sb5h, $sb5h.Capacity)
        if ($sb5h.ToString().IndexOf('s5_text150_clip.mp4', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { break }
        Start-Sleep -Milliseconds 120
    }
    Start-Sleep -Milliseconds 250

    # Go to Time (Ctrl+G) at 150%
    [void][UiaWin32Helper]::SetForegroundWindow($h2)
    [UiaWin32Helper]::SendCtrlKey(0x47)
    $gtWin = $null
    $dlG = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlG) {
        $gtWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p2.Id) | Where-Object { $_.Hwnd -ne $h2 -and $_.Hwnd -ne $scWin.Hwnd -and (Test-IsPseudoLocalized $_.Title) } | Select-Object -First 1
        if ($gtWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $gtWin) { throw "[S5h] Ctrl+G did not open Go to Time at 150%." }
    $gtEl = [System.Windows.Automation.AutomationElement]::FromHandle($gtWin.Hwnd)
    $gtClip = @(Test-NoCaptionClipping -RootEl $gtEl -Walker $Walker -ContextLabel 'GoTo150' -FontSizePt 13.5)
    if ($gtClip.Count -gt 0) {
        throw "[S5h] Go to Time @ 150% clipping: $($gtClip -join '; ')"
    }
    [void][UiaWin32Helper]::SetForegroundWindow($gtWin.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 150

    Close-Cleanly -Proc $p2 -Hwnd $h2
    $s2 = Get-Content -LiteralPath $s5hSettingsPath -Raw | ConvertFrom-Json
    if ([int]$s2.TextSizePercent -ne 150) {
        throw "[S5h] TextSizePercent lost after second restart: $($s2.TextSizePercent)."
    }
    Write-UiaLog "TEXT_SIZE_150_PSEUDO_OK=True RESTART_PERSISTED=True LIST_ROW_H_100=$([int]$rowH100) LIST_ROW_H_150=$([int]$rowH150) PIC_SOUND_150_CLIPPED=0 PIC_SOUND_150_OVERLAPPED=0 SHORTCUTS_150_CLIPPED=0 GOTO_150_CLIPPED=0"
}

function Invoke-PseudoLocaleSession {
    param(
        [string]$PseudoExe,
        [string]$WorkRoot,
        [object[]]$InteractiveTypes,
        [System.Windows.Automation.TreeWalker]$Walker,
        [System.Collections.Generic.List[System.Diagnostics.Process]]$SpawnedProcs,
        [string]$SampleVideoPath = ''
    )
    $resolvedPseudo = (Resolve-Path -LiteralPath $PseudoExe).Path
    $s5Profile = Join-Path $WorkRoot 's5_pseudo_profile'
    New-Item -ItemType Directory -Force -Path $s5Profile | Out-Null
    Write-UiaLog "Starting Session 5 (pseudo-locale qps-ploc UIA + no-clipping check) with MEDIAPLAYER_DATA_DIR=$s5Profile"

    $prevCultureEnv = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_UI_CULTURE', 'Process')
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_UI_CULTURE', $null, 'Process')
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', $null, 'Process')
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5Profile, 'Process')

    try {
        $p5 = Start-Process -FilePath $resolvedPseudo -PassThru
        $SpawnedProcs.Add($p5)

        $hwnd5 = Wait-UntilReady -Proc $p5 -ProfileDir $s5Profile -TimeoutSeconds 60
        $main5 = Get-MainAutomationElement -Hwnd $hwnd5 -ProcessId $p5.Id

        if (-not (Test-IsPseudoLocalized ([string]$main5.Current.Name))) {
            throw "[S5] Main window title is not pseudo-localized: '$($main5.Current.Name)'."
        }

        $s5Audit = Get-MainWindowAudit -MainEl $main5 -Walker $Walker -InteractiveTypes $InteractiveTypes -SessionLabel 'S5' -MatchSeekBySliderRole
        $mainPseudoOk = 0
        foreach ($entry in $s5Audit.Elements) {
            if (-not (Test-IsPseudoLocalized $entry.Name)) {
                throw "[S5] Main window control [$($entry.ControlType)] is NOT pseudo-localized: '$($entry.Name)'."
            }
            $mainPseudoOk++
        }
        $menuBar = $main5.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuBar)))
        if ($menuBar -and -not (Test-IsPseudoLocalized ([string]$menuBar.Current.Name))) {
            throw "[S5] MenuBar name is NOT pseudo-localized: '$($menuBar.Current.Name)'."
        }
        $clippedAll = New-Object System.Collections.Generic.List[string]
        $overlappedAll = New-Object System.Collections.Generic.List[string]
        foreach ($c in (Test-NoCaptionClipping -RootEl $main5 -Walker $Walker -ContextLabel 'Main')) { $clippedAll.Add($c) }

        # Check MenuBar direct children (MenuItem / Button): bounds inside MenuBar, caption clipping, sibling overlap
        if ($menuBar) {
            $mbRect = $menuBar.Current.BoundingRectangle
            $mbChildCond = New-Object System.Windows.Automation.OrCondition(
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)),
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
            )
            $mbChildren = @($menuBar.FindAll([System.Windows.Automation.TreeScope]::Children, $mbChildCond))
            $mbFont = New-Object System.Drawing.Font('Segoe UI', 9.0)
            $mbFlags = [System.Windows.Forms.TextFormatFlags]::SingleLine -bor [System.Windows.Forms.TextFormatFlags]::NoPrefix
            try {
                for ($i = 0; $i -lt $mbChildren.Count; $i++) {
                    $ch = $mbChildren[$i]
                    $chName = [string]$ch.Current.Name
                    $chRect = $ch.Current.BoundingRectangle
                    if ($chRect.IsEmpty -or $chRect.Width -le 0 -or $chRect.Height -le 0) {
                        $clippedAll.Add("MenuBar::$chName has empty BoundingRectangle")
                        continue
                    }
                    if (-not $mbRect.IsEmpty) {
                        if ($chRect.Left -lt ($mbRect.Left - 2) -or $chRect.Right -gt ($mbRect.Right + 2) -or
                            $chRect.Top -lt ($mbRect.Top - 2) -or $chRect.Bottom -gt ($mbRect.Bottom + 2)) {
                            $clippedAll.Add("MenuBar::$chName overflows MenuBar (child=$($chRect.Left)..$($chRect.Right)x$($chRect.Top)..$($chRect.Bottom), bar=$($mbRect.Left)..$($mbRect.Right)x$($mbRect.Top)..$($mbRect.Bottom))")
                        }
                    }
                    if ($ch.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem) {
                        $caption = Remove-SingleMnemonic $chName
                        if (-not [string]::IsNullOrWhiteSpace($caption)) {
                            $sz = [System.Windows.Forms.TextRenderer]::MeasureText($caption, $mbFont, [System.Drawing.Size]::Empty, $mbFlags)
                            if ($sz.Width -gt ($chRect.Width + 2)) {
                                $clippedAll.Add("MenuBar::MenuItem '$caption' ($($sz.Width)px > $([int]$chRect.Width)px)")
                            }
                        }
                    }
                    for ($j = $i + 1; $j -lt $mbChildren.Count; $j++) {
                        $cbRect = $mbChildren[$j].Current.BoundingRectangle
                        if ($cbRect.IsEmpty) { continue }
                        $ix = [Math]::Min($chRect.Right, $cbRect.Right) - [Math]::Max($chRect.Left, $cbRect.Left)
                        $iy = [Math]::Min($chRect.Bottom, $cbRect.Bottom) - [Math]::Max($chRect.Top, $cbRect.Top)
                        if ($ix -gt 1 -and $iy -gt 1) {
                            $overlappedAll.Add("MenuBar: '$chName' overlaps '$($mbChildren[$j].Current.Name)' (${ix}x${iy})")
                        }
                    }
                }
            }
            finally {
                $mbFont.Dispose()
            }
        }

        # Check MainForm non-MenuBar counted controls for pairwise bounding-rect overlap
        $mainNonMenu = @($s5Audit.Elements | Where-Object { -not $_.IsMenuStripItem })
        for ($i = 0; $i -lt $mainNonMenu.Count; $i++) {
            $ra = $mainNonMenu[$i].Element.Current.BoundingRectangle
            if ($ra.IsEmpty) { continue }
            for ($j = $i + 1; $j -lt $mainNonMenu.Count; $j++) {
                $rb = $mainNonMenu[$j].Element.Current.BoundingRectangle
                if ($rb.IsEmpty) { continue }
                $ix = [Math]::Min($ra.Right, $rb.Right) - [Math]::Max($ra.Left, $rb.Left)
                $iy = [Math]::Min($ra.Bottom, $rb.Bottom) - [Math]::Max($ra.Top, $rb.Top)
                if ($ix -gt 1 -and $iy -gt 1) {
                    $overlappedAll.Add("Main: '$($mainNonMenu[$i].Name)' overlaps '$($mainNonMenu[$j].Name)' (${ix}x${iy})")
                }
            }
        }
        Write-UiaLog "[S5] Main window verified: title='$($main5.Current.Name)' $mainPseudoOk/$($s5Audit.Checked) controls pseudo-localized (excluded=$($s5Audit.ExcludedCount))"

        # Open Picture & Sound via Ctrl+E
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd5)
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendCtrlKey(0x45)
        $picWin = $null
        $picDl = [DateTime]::UtcNow.AddSeconds(10)
        while ([DateTime]::UtcNow -lt $picDl) {
            $picWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5.Id) |
                Where-Object { $_.Hwnd -ne $hwnd5 -and (Test-IsPseudoLocalized $_.Title) } |
                Select-Object -First 1
            if ($picWin) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $picWin) {
            throw "[S5] Ctrl+E did not open pseudo-localized Picture & Sound dialog within 10s."
        }
        $picEl = [System.Windows.Automation.AutomationElement]::FromHandle($picWin.Hwnd)
        $dlgTypes = $InteractiveTypes + @([System.Windows.Automation.ControlType]::CheckBox)
        $picAll = $picEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $picControls = New-Object System.Collections.Generic.List[object]
        $picUnnamed = 0
        $picPseudoOk = 0
        foreach ($el in $picAll) {
            $ct = $el.Current.ControlType
            if ($dlgTypes -notcontains $ct) { continue }
            $parent = $null
            try { $parent = $Walker.GetParent($el) } catch { }
            if ($parent -and $parent.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar) { continue }
            if ($ct -eq [System.Windows.Automation.ControlType]::Button -and $parent -and $parent.Current.ControlType -in @([System.Windows.Automation.ControlType]::Slider, [System.Windows.Automation.ControlType]::ComboBox)) { continue }
            if (-not $el.Current.IsKeyboardFocusable) { continue }
            $name = [string]$el.Current.Name
            if ([string]::IsNullOrWhiteSpace($name)) {
                $picUnnamed++
                continue
            }
            $picControls.Add($el)
            if (-not (Test-IsPseudoLocalized $name)) {
                throw "[S5] Picture & Sound control [$($ct.ProgrammaticName)] is NOT pseudo-localized: '$name'."
            }
            $picPseudoOk++
        }
        if ($picUnnamed -gt 0) {
            throw "[S5] Picture & Sound has $picUnnamed unnamed control(s)."
        }
        if ($picControls.Count -ne 25) {
            throw "[S5] Expected 25 focusable Picture & Sound controls, found $($picControls.Count)."
        }
        foreach ($c in (Test-NoCaptionClipping -RootEl $picEl -Walker $Walker -ContextLabel 'PicSound')) { $clippedAll.Add($c) }
        # Check sibling overlaps among visible Picture & Sound leaf controls
        for ($i = 0; $i -lt $picControls.Count; $i++) {
            $ra = $picControls[$i].Current.BoundingRectangle
            if ($ra.IsEmpty) { continue }
            for ($j = $i + 1; $j -lt $picControls.Count; $j++) {
                $rb = $picControls[$j].Current.BoundingRectangle
                if ($rb.IsEmpty) { continue }
                $ix = [Math]::Min($ra.Right, $rb.Right) - [Math]::Max($ra.Left, $rb.Left)
                $iy = [Math]::Min($ra.Bottom, $rb.Bottom) - [Math]::Max($ra.Top, $rb.Top)
                if ($ix -gt 1 -and $iy -gt 1) {
                    $overlappedAll.Add("PicSound: '$($picControls[$i].Current.Name)' overlaps '$($picControls[$j].Current.Name)' (${ix}x${iy})")
                }
            }
        }
        [void][UiaWin32Helper]::SetForegroundWindow($picWin.Hwnd)
        [UiaWin32Helper]::SendKey(0x1B)
        Start-Sleep -Milliseconds 200
        Write-UiaLog "[S5] Picture & Sound verified: title='$($picWin.Title)' $picPseudoOk/$($picControls.Count) controls pseudo-localized"

        # Open Keyboard Shortcuts via F1
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd5)
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendKey(0x70) # F1
        $scWin = $null
        $scDl = [DateTime]::UtcNow.AddSeconds(10)
        while ([DateTime]::UtcNow -lt $scDl) {
            $scWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5.Id) |
                Where-Object { $_.Hwnd -ne $hwnd5 -and $picWin.Hwnd -ne $_.Hwnd -and (Test-IsPseudoLocalized $_.Title) } |
                Select-Object -First 1
            if ($scWin) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $scWin) {
            throw "[S5] F1 did not open pseudo-localized Keyboard Shortcuts dialog within 10s."
        }
        $scEl = [System.Windows.Automation.AutomationElement]::FromHandle($scWin.Hwnd)
        foreach ($c in (Test-NoCaptionClipping -RootEl $scEl -Walker $Walker -ContextLabel 'Shortcuts')) { $clippedAll.Add($c) }
        $scTable = $scEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Table)))
        if (-not $scTable) {
            throw "[S5] Keyboard Shortcuts ListView/Table not found."
        }
        $tablePat = $null
        if (-not $scTable.TryGetCurrentPattern([System.Windows.Automation.TablePattern]::Pattern, [ref]$tablePat)) {
            throw "[S5] Keyboard Shortcuts Table does not expose TablePattern."
        }
        $headers = @($tablePat.Current.GetColumnHeaders())
        if ($headers.Count -ne 2) {
            throw "[S5] Expected 2 columns in Keyboard Shortcuts, got $($headers.Count)."
        }
        $colWidths = @()
        foreach ($h in $headers) {
            if (-not (Test-IsPseudoLocalized ([string]$h.Current.Name))) {
                throw "[S5] Keyboard Shortcuts column header not pseudo-localized: '$($h.Current.Name)'."
            }
            $colWidths += [double]$h.Current.BoundingRectangle.Width
        }

        $liCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::ListItem)
        $txtCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Text)
        $rowItems = @($scTable.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond))
        $rowCount = $rowItems.Count
        $scFont = New-Object System.Drawing.Font('Segoe UI', 9.0)
        $scBoldFont = New-Object System.Drawing.Font('Segoe UI', 9.0, [System.Drawing.FontStyle]::Bold)
        $scFlags = [System.Windows.Forms.TextFormatFlags]::SingleLine -bor [System.Windows.Forms.TextFormatFlags]::NoPrefix
        $shortcutsPseudoOk = 0
        $groupsPseudoOk = 0
        try {
            for ($hIdx = 0; $hIdx -lt $headers.Count; $hIdx++) {
                $hText = [string]$headers[$hIdx].Current.Name
                $hMeasured = [System.Windows.Forms.TextRenderer]::MeasureText($hText, $scFont, [System.Drawing.Size]::Empty, $scFlags).Width
                if ($colWidths[$hIdx] -gt 0 -and $hMeasured -gt ($colWidths[$hIdx] + 2)) {
                    $clippedAll.Add("Shortcuts header $hIdx '$hText' (${hMeasured}px > $([int]$colWidths[$hIdx])px)")
                }
            }
            for ($r = 0; $r -lt $rowCount; $r++) {
                $cells = @($rowItems[$r].FindAll([System.Windows.Automation.TreeScope]::Children, $txtCond))
                if ($cells.Count -lt 2) {
                    throw "[S5] Keyboard Shortcuts row $r exposed $($cells.Count) Text cell(s), expected 2 (name='$($rowItems[$r].Current.Name)')."
                }
                $cell0 = [string]$cells[0].Current.Name
                $cell1 = [string]$cells[1].Current.Name
                if ([string]::IsNullOrWhiteSpace($cell1)) {
                    if (-not (Test-IsPseudoLocalized $cell0)) {
                        throw "[S5] Keyboard Shortcuts group header row $r not pseudo-localized: '$cell0'."
                    }
                    $grpMeasured = [System.Windows.Forms.TextRenderer]::MeasureText($cell0, $scBoldFont, [System.Drawing.Size]::Empty, $scFlags).Width
                    if ($colWidths[0] -gt 0 -and $grpMeasured -gt ($colWidths[0] + 2)) {
                        $clippedAll.Add("Shortcuts group $r '$cell0' (${grpMeasured}px > $([int]$colWidths[0])px)")
                    }
                    $groupsPseudoOk++
                }
                else {
                    if (-not (Test-IsPseudoLocalized $cell1)) {
                        throw "[S5] Keyboard Shortcuts action row $r not pseudo-localized: '$cell1'."
                    }
                    $measured = [System.Windows.Forms.TextRenderer]::MeasureText($cell1, $scFont, [System.Drawing.Size]::Empty, $scFlags).Width
                    if ($colWidths[1] -gt 0 -and $measured -gt ($colWidths[1] + 2)) {
                        $clippedAll.Add("Shortcuts row $r '$cell1' (${measured}px > $([int]$colWidths[1])px)")
                    }
                    $shortcutsPseudoOk++
                }
            }
        }
        finally {
            $scFont.Dispose()
            $scBoldFont.Dispose()
        }
        if ($groupsPseudoOk -ne 5) {
            throw "[S5] Expected 5 pseudo-localized shortcut group headers, found $groupsPseudoOk (rows=$rowCount)."
        }
        if ($shortcutsPseudoOk -ne 56) {
            throw "[S5] Expected 56 pseudo-localized shortcut rows, found $shortcutsPseudoOk (groups=$groupsPseudoOk, rows=$rowCount)."
        }
        [void][UiaWin32Helper]::SetForegroundWindow($scWin.Hwnd)
        [UiaWin32Helper]::SendKey(0x1B)
        Start-Sleep -Milliseconds 200
        Write-UiaLog "[S5] Keyboard Shortcuts verified: $shortcutsPseudoOk/56 shortcuts + $groupsPseudoOk groups + 2 headers pseudo-localized"

        if ($clippedAll.Count -gt 0) {
            throw "[S5] Found $($clippedAll.Count) clipped text control(s): $($clippedAll -join '; ')"
        }
        if ($overlappedAll.Count -gt 0) {
            throw "[S5] Found $($overlappedAll.Count) overlapping control pair(s): $($overlappedAll -join '; ')"
        }

        Close-Cleanly -Proc $p5 -Hwnd $hwnd5

        # Session 5b: Launch pseudo-locale build against a 30-file folder to verify scan-progress messages are pseudo-localized.
        $scanProgressOk = $false
        $matchedScanProgress = ''
        if ([string]::IsNullOrWhiteSpace($SampleVideoPath) -or -not (Test-Path -LiteralPath $SampleVideoPath)) {
            throw "[S5] SampleVideoPath missing for scan-progress pseudo-locale check: '$SampleVideoPath'."
        }
        $s5ScanProfile = Join-Path $WorkRoot 's5_pseudo_scan_profile'
        $s5ScanDir = Join-Path $WorkRoot 's5_pseudo_scan_media'
        New-Item -ItemType Directory -Force -Path $s5ScanProfile, $s5ScanDir | Out-Null
        $fileIdx = 0
        for ($sub = 1; $sub -le 3; $sub++) {
            $subDir = Join-Path $s5ScanDir "sub$sub"
            New-Item -ItemType Directory -Force -Path $subDir | Out-Null
            for ($k = 1; $k -le 10; $k++) {
                $fileIdx++
                $destClip = Join-Path $subDir ("clip_{0:D2}.mp4" -f $fileIdx)
                [System.IO.File]::Copy($SampleVideoPath, $destClip, $true)
            }
        }
        $pseudoScanningPrefix = "[$([char]0x0160)$([char]0x00E7)$([char]0x00E1)$([char]0x00F1)$([char]0x00F1)$([char]0x00ED)$([char]0x00F1)$([char]0x011F)"
        $seenScanStatuses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5ScanProfile, 'Process')
        $p5Scan = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$s5ScanDir`"" -PassThru
        $SpawnedProcs.Add($p5Scan)
        $hwndScan = [IntPtr]::Zero
        $hwndScanDl = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $hwndScanDl) {
            if ($p5Scan.HasExited) { throw "[S5] Pseudo-locale scan-progress process exited early (code $($p5Scan.ExitCode))." }
            $winsScan = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5Scan.Id)
            $topScan = $winsScan | Where-Object { $_.ClassName -ne '#32770' -and $_.Hwnd -ne [IntPtr]::Zero } | Select-Object -First 1
            if ($topScan) { $hwndScan = $topScan.Hwnd; break }
            Start-Sleep -Milliseconds 50
        }
        if ($hwndScan -eq [IntPtr]::Zero) { throw "[S5] Could not find main window handle for pseudo-locale scan-progress session." }
        $main5Scan = [System.Windows.Automation.AutomationElement]::FromHandle($hwndScan)
        $scanDl = [DateTime]::UtcNow.AddSeconds(30)
        $scanReadyAt = $null
        while ([DateTime]::UtcNow -lt $scanDl) {
            if ($p5Scan.HasExited) { break }
            foreach ($st in (Get-StatusBarTexts -MainEl $main5Scan)) {
                [void]$seenScanStatuses.Add($st)
                if (-not (Test-IsPseudoLocalized $st)) {
                    throw "[S5] Observed NON-pseudo-localized status during folder scan: '$st'."
                }
                if (-not $scanProgressOk -and ($st.StartsWith($pseudoScanningPrefix, [System.StringComparison]::Ordinal) -or $st -match '\(\d+/\d+\)')) {
                    if ($st.IndexOf('Scanning ', [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or $st.IndexOf('Probing media', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        throw "[S5] Scan-progress status contained raw English text: '$st'."
                    }
                    $scanProgressOk = $true
                    $matchedScanProgress = $st
                }
            }
            if ($scanProgressOk -and $null -eq $scanReadyAt) {
                $scanReadyAt = [DateTime]::UtcNow
            }
            if ($scanProgressOk -and $null -ne $scanReadyAt -and ([DateTime]::UtcNow - $scanReadyAt).TotalSeconds -ge 2.0) {
                break
            }
            Start-Sleep -Milliseconds 25
        }
        Close-Cleanly -Proc $p5Scan -Hwnd $hwndScan
        if ($seenScanStatuses.Count -eq 0) {
            throw "[S5] Observed 0 status texts during pseudo-locale folder scan."
        }
        if (-not $scanProgressOk) {
            throw "[S5] Did not observe a pseudo-localized scan-progress message. Seen: [$($seenScanStatuses -join ' || ')]"
        }
        Write-UiaLog "[S5] Scan-progress pseudo-localized: '$matchedScanProgress' (observed $($seenScanStatuses.Count) distinct status texts)"

        # Session 5c: Launch pseudo-locale build against an exclusively locked corrupt clip to verify "Couldn't play" is pseudo-localized.
        $couldntPlayOk = $false
        $matchedCouldntPlay = ''
        $s5ErrProfile = Join-Path $WorkRoot 's5_pseudo_err_profile'
        $s5BadDir = Join-Path $WorkRoot 's5_pseudo_bad_media'
        New-Item -ItemType Directory -Force -Path $s5ErrProfile, $s5BadDir | Out-Null
        $badClip = Join-Path $s5BadDir 'unplayable_locked.mp4'
        $badBytes = New-Object byte[] 64
        $badAscii = [System.Text.Encoding]::ASCII.GetBytes('NOT_A_VALID_VIDEO_FILE')
        [Array]::Copy($badAscii, $badBytes, $badAscii.Length)
        [System.IO.File]::WriteAllBytes($badClip, $badBytes)
        $pseudoCouldntPlayPrefix = "[$([char]0x00C7)$([char]0x00F3)$([char]0x00FA)$([char]0x0142)$([char]0x0111)$([char]0x00F1)'$([char]0x0163) p$([char]0x0142)$([char]0x00E1)$([char]0x00FD) "
        $seenErrStatuses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        $lockStream = [System.IO.File]::Open($badClip, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        try {
            [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5ErrProfile, 'Process')
            $p5Err = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$badClip`"" -PassThru
            $SpawnedProcs.Add($p5Err)
            $hwndErr = Wait-UntilReady -Proc $p5Err -ProfileDir $s5ErrProfile -TimeoutSeconds 60
            $main5Err = [System.Windows.Automation.AutomationElement]::FromHandle($hwndErr)
            $errDl = [DateTime]::UtcNow.AddSeconds(25)
            while ([DateTime]::UtcNow -lt $errDl) {
                if ($p5Err.HasExited) { break }
                foreach ($st in (Get-StatusBarTexts -MainEl $main5Err)) {
                    [void]$seenErrStatuses.Add($st)
                    if (-not (Test-IsPseudoLocalized $st)) {
                        throw "[S5] Observed NON-pseudo-localized status during playback-error check: '$st'."
                    }
                    if ($st.StartsWith($pseudoCouldntPlayPrefix, [System.StringComparison]::Ordinal)) {
                        if ($st.IndexOf("Couldn't play", [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                            throw "[S5] Playback-error status contained raw English text: '$st'."
                        }
                        $couldntPlayOk = $true
                        $matchedCouldntPlay = $st
                        break
                    }
                }
                if ($couldntPlayOk) { break }
                Start-Sleep -Milliseconds 50
            }
            Close-Cleanly -Proc $p5Err -Hwnd $hwndErr
        }
        finally {
            if ($lockStream) { $lockStream.Dispose() }
        }
        if (-not $couldntPlayOk) {
            throw "[S5] Did not observe pseudo-localized Couldn't play status within 25s. Seen: [$($seenErrStatuses -join ' || ')]"
        }
        Write-UiaLog "[S5] Couldnt-play pseudo-localized: '$matchedCouldntPlay'"

        # Session 5d: Launch pseudo-locale build against an oversized (17 MB) .m3u playlist to verify PlaylistFiles error is pseudo-localized.
        $s5PlProfile = Join-Path $WorkRoot 's5_pseudo_pl_profile'
        New-Item -ItemType Directory -Force -Path $s5PlProfile | Out-Null
        $bigM3u = Join-Path $s5PlProfile 'oversized.m3u'
        $bigFs = [System.IO.File]::Create($bigM3u)
        try {
            $headerBytes = [System.Text.Encoding]::UTF8.GetBytes("#EXTM3U`n")
            $bigFs.Write($headerBytes, 0, $headerBytes.Length)
            $bigFs.SetLength(17L * 1024L * 1024L)
        }
        finally {
            $bigFs.Dispose()
        }
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5PlProfile, 'Process')
        $p5Pl = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$bigM3u`"" -PassThru
        $SpawnedProcs.Add($p5Pl)
        $hwndPl = Wait-UntilReady -Proc $p5Pl -ProfileDir $s5PlProfile -TimeoutSeconds 60
        $plDlgText = ''
        $plDlgTitle = ''
        $plDlgHwnd = [IntPtr]::Zero
        $plDl = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $plDl) {
            if ($p5Pl.HasExited) { break }
            foreach ($w in [UiaWin32Helper]::GetVisibleWindowsForProcess($p5Pl.Id)) {
                if ($w.ClassName -eq '#32770') {
                    $plDlgHwnd = $w.Hwnd
                    $plDlgTitle = [string]$w.Title
                    $parts = New-Object System.Collections.Generic.List[string]
                    # Read #32770 child Static text via pure Win32 EnumChildWindows (never call UIA FromHandle on #32770 first).
                    foreach ($ct in [UiaWin32Helper]::GetDialogChildTexts($w.Hwnd)) {
                        if (-not [string]::IsNullOrWhiteSpace($ct)) { $parts.Add($ct) }
                    }
                    if ($parts.Count -eq 0) {
                        try {
                            $dlgEl = [System.Windows.Automation.AutomationElement]::FromHandle($w.Hwnd)
                            $txtCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
                            foreach ($tNode in $dlgEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, $txtCond)) {
                                $txtVal = [string]$tNode.Current.Name
                                if ([string]::IsNullOrWhiteSpace($txtVal)) {
                                    $tHwnd = [IntPtr]$tNode.Current.NativeWindowHandle
                                    if ($tHwnd -ne [IntPtr]::Zero) { $txtVal = [UiaWin32Helper]::GetControlTextLong($tHwnd).Trim() }
                                }
                                if (-not [string]::IsNullOrWhiteSpace($txtVal)) { $parts.Add($txtVal.Trim()) }
                            }
                        }
                        catch { }
                    }
                    $plDlgText = ($parts.ToArray() -join ' ')
                    if (-not [string]::IsNullOrWhiteSpace($plDlgText)) { break }
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($plDlgText)) { break }
            Start-Sleep -Milliseconds 100
        }
        if ([string]::IsNullOrWhiteSpace($plDlgText)) {
            $diagWin = [UiaWin32Helper]::DescribeVisibleWindows($p5Pl.Id)
            throw "[S5] Opening oversized 17 MB .m3u did not display an error dialog within 20s. Visible windows: $diagWin"
        }
        if (-not (Test-IsPseudoLocalized $plDlgTitle)) {
            throw "[S5] Playlist-open error dialog title was not pseudo-localized: '$plDlgTitle'."
        }
        if (-not (Test-IsPseudoLocalized $plDlgText) -or -not $plDlgText.Contains('17 MB') -or $plDlgText.IndexOf('maximum supported size', [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or $plDlgText.IndexOf("Couldn't add", [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "[S5] Playlist-open error dialog was not pseudo-localized: '$plDlgText'."
        }
        [void][UiaWin32Helper]::DismissMessageBox($plDlgHwnd)
        $plCloseDl = [DateTime]::UtcNow.AddSeconds(5)
        $plRetried = $false
        while ([DateTime]::UtcNow -lt $plCloseDl) {
            $stillPl = [UiaWin32Helper]::FindDialog($p5Pl.Id, '')
            if ($stillPl -eq [IntPtr]::Zero) { break }
            if (-not $plRetried -and ($plCloseDl - [DateTime]::UtcNow).TotalSeconds -lt 4.0) {
                [void][UiaWin32Helper]::DismissMessageBox($stillPl)
                $plRetried = $true
            }
            Start-Sleep -Milliseconds 100
        }
        Close-Cleanly -Proc $p5Pl -Hwnd $hwndPl
        Write-UiaLog "[S5] Playlist-open error pseudo-localized: title='$plDlgTitle' body='$plDlgText'"

        # Session 5e: Launch pseudo-locale build with consent accepted, toggle View > Enable Face Detection, and verify live face summary bar text is pseudo-localized.
        $s5FaceProfile = Join-Path $WorkRoot 's5_pseudo_face_profile'
        New-Item -ItemType Directory -Force -Path $s5FaceProfile | Out-Null
        $utf8NoBomFace = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText((Join-Path $s5FaceProfile 'settings.json'), '{"SettingsVersion":"11","FaceAnalysisConsentAccepted":true,"FaceAnalysisEnabled":false,"LoopMode":1,"PlayOnAdd":true}', $utf8NoBomFace)
        $s2ModelsForS5 = Join-Path $WorkRoot 's2_profile\Models'
        $s5HasLiveFaceInput = $false
        $p5FaceArgs = $null
        if (-not $PseudoLocaleOnly -and (Test-Path -LiteralPath $s2ModelsForS5) -and -not [string]::IsNullOrWhiteSpace($SampleVideoPath) -and (Test-Path -LiteralPath $SampleVideoPath)) {
            $s5ModelsDest = Join-Path $s5FaceProfile 'Models'
            Copy-Item -LiteralPath $s2ModelsForS5 -Destination $s5ModelsDest -Recurse -Force
            $p5FaceArgs = "`"$SampleVideoPath`""
            $s5HasLiveFaceInput = $true
        }
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5FaceProfile, 'Process')
        if ($p5FaceArgs) {
            $p5Face = Start-Process -FilePath $resolvedPseudo -ArgumentList $p5FaceArgs -PassThru
        }
        else {
            $p5Face = Start-Process -FilePath $resolvedPseudo -PassThru
        }
        $SpawnedProcs.Add($p5Face)
        $hwndFace = Wait-UntilReady -Proc $p5Face -ProfileDir $s5FaceProfile -TimeoutSeconds 60
        $main5Face = [System.Windows.Automation.AutomationElement]::FromHandle($hwndFace)
        [void][UiaWin32Helper]::SetForegroundWindow($hwndFace)
        # Open View menu via UIA ExpandCollapsePattern on top-level MenuBar item index 2 (File=0, Playback=1, View=2)
        # so opening does not depend on English Alt+V mnemonics under qps-ploc.
        $menuBarCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuBar)
        $menuBarEl = $main5Face.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $menuBarCond)
        if (-not $menuBarEl) { throw "[S5] Could not find MenuBar for face summary pseudo-locale check." }
        $miCondTop = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
        $topMenus = $menuBarEl.FindAll([System.Windows.Automation.TreeScope]::Children, $miCondTop)
        if ($topMenus.Count -lt 3) { throw "[S5] Expected at least 3 top-level MenuBar items, got $($topMenus.Count)." }
        $viewTop = $topMenus[2]
        $viewExpObj = $null
        $viewInvObj = $null
        if ($viewTop.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$viewExpObj)) {
            ([System.Windows.Automation.ExpandCollapsePattern]$viewExpObj).Expand()
        }
        elseif ($viewTop.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$viewInvObj)) {
            ([System.Windows.Automation.InvokePattern]$viewInvObj).Invoke()
        }
        else {
            [UiaWin32Helper]::SendAltKey(0x56)
        }
        $viewPopup = $null
        $vpDl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $vpDl) {
            $miCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
            foreach ($w in [UiaWin32Helper]::GetVisibleWindowsForProcess($p5Face.Id)) {
                if ($w.Hwnd -eq $hwndFace -or $w.ClassName -eq '#32770') { continue }
                try {
                    $popEl = [System.Windows.Automation.AutomationElement]::FromHandle($w.Hwnd)
                    $items = $popEl.FindAll([System.Windows.Automation.TreeScope]::Children, $miCond)
                    if ($items.Count -gt 0) {
                        $viewPopup = $items
                        break
                    }
                }
                catch { }
            }
            if ($viewPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $viewPopup) { throw "[S5] View menu did not open for face summary pseudo-locale check." }
        $pseudoEnablePrefix = "[$([char]0x00C9)$([char]0x00F1)$([char]0x00E1)$([char]0x0062)$([char]0x0142)$([char]0x00E9) "
        $exactEnableEl = $null
        foreach ($mi in $viewPopup) {
            $miName = [string]$mi.Current.Name
            if ($miName.IndexOf('Enable Face Detection', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "[S5] View menu item contained raw English text: '$miName'."
            }
            if ($miName.StartsWith($pseudoEnablePrefix, [System.StringComparison]::Ordinal)) {
                $exactEnableEl = $mi
                break
            }
        }
        if (-not $exactEnableEl) {
            $seenNames = ($viewPopup | ForEach-Object { [string]$_.Current.Name }) -join ' || '
            throw "[S5] Could not locate pseudo-localized 'Enable Face Detection' item in View menu: [$seenNames]"
        }
        ($exactEnableEl.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        $faceSummaryText = ''
        $fsTimeoutSec = if ($s5HasLiveFaceInput) { 12 } else { 8 }
        $fsDl = [DateTime]::UtcNow.AddSeconds($fsTimeoutSec)
        $txtCondF = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
        $faceSummaryAccPrefix = "[F$([char]0x00E1)$([char]0x00E7)$([char]0x00E9) $([char]0x0111)$([char]0x00E9)$([char]0x0163)$([char]0x00E9)$([char]0x00E7)$([char]0x0163)$([char]0x00ED)$([char]0x00F3)$([char]0x00F1)"
        while ([DateTime]::UtcNow -lt $fsDl) {
            foreach ($node in $main5Face.FindAll([System.Windows.Automation.TreeScope]::Descendants, $txtCondF)) {
                $nodeName = [string]$node.Current.Name
                if ($nodeName -eq 'Face detection summary') {
                    throw "[S5] Face detection summary AccessibleName was raw English!"
                }
                if ($nodeName.StartsWith($faceSummaryAccPrefix, [System.StringComparison]::Ordinal)) {
                    $nh = [IntPtr]$node.Current.NativeWindowHandle
                    if ($nh -ne [IntPtr]::Zero) {
                        $cand = [UiaWin32Helper]::GetControlTextLong($nh).Trim()
                        if (-not [string]::IsNullOrWhiteSpace($cand)) {
                            $faceSummaryText = $cand
                            break
                        }
                    }
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($faceSummaryText)) {
                if (-not $s5HasLiveFaceInput -or ($faceSummaryText -match '\d')) {
                    break
                }
            }
            Start-Sleep -Milliseconds 150
        }
        Close-Cleanly -Proc $p5Face -Hwnd $hwndFace
        if ([string]::IsNullOrWhiteSpace($faceSummaryText)) {
            throw "[S5] Could not read visible pseudo-localized face detection summary label after enabling Face Detection."
        }
        foreach ($rawFaceTok in @('No faces detected', 'face tracked', 'faces tracked', 'Ages:', 'Genders:', 'Races:')) {
            if ($faceSummaryText.IndexOf($rawFaceTok, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "[S5] Live face summary text contained raw English '$rawFaceTok': '$faceSummaryText'."
            }
        }
        if (-not (Test-IsPseudoLocalized $faceSummaryText)) {
            throw "[S5] Live face summary text was not pseudo-localized: '$faceSummaryText'."
        }
        Write-UiaLog "[S5] Face summary pseudo-localized (liveInput=$s5HasLiveFaceInput): '$faceSummaryText'"

        # Session 5f-A: Verify a canonical stored face label renders in pseudo-localized form in the playlist
        # while the canonical English value in playlist.db remains untouched.
        if ([string]::IsNullOrWhiteSpace($SampleVideoPath) -or -not (Test-Path -LiteralPath $SampleVideoPath)) {
            throw "[S5] SampleVideoPath missing for face-label pseudo-locale check: '$SampleVideoPath'."
        }
        $s5FaceLblProfile = Join-Path $WorkRoot 's5_pseudo_face_lbl_profile'
        $s5FaceLblMedia = Join-Path $WorkRoot 's5_pseudo_face_lbl_media'
        New-Item -ItemType Directory -Force -Path $s5FaceLblProfile, $s5FaceLblMedia | Out-Null
        $faceLabelClip = Join-Path $s5FaceLblMedia 'face_label_clip.mp4'
        [System.IO.File]::Copy($SampleVideoPath, $faceLabelClip, $true)
        $utf8NoBom5f = New-Object System.Text.UTF8Encoding($false)
        $s5fFaceSettings = '{"SettingsVersion":"11","ShowExtendedPlaylistColumns":true,"PlaylistColumnOrderKeys":["filename","faceSubjects","probeErrorMessage"],"PlayOnAdd":false}'
        [System.IO.File]::WriteAllText((Join-Path $s5FaceLblProfile 'settings.json'), $s5fFaceSettings, $utf8NoBom5f)

        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5FaceLblProfile, 'Process')
        $p5FaceLblSeed = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$faceLabelClip`"" -PassThru
        $SpawnedProcs.Add($p5FaceLblSeed)
        $hwndFaceLblSeed = Wait-UntilReady -Proc $p5FaceLblSeed -ProfileDir $s5FaceLblProfile -TimeoutSeconds 60
        $s5FaceLblDb = Join-Path $s5FaceLblProfile 'playlist.db'
        $seedDl = [DateTime]::UtcNow.AddSeconds(20)
        $seededCount = 0
        while ([DateTime]::UtcNow -lt $seedDl) {
            try {
                $seededCount = [int](Invoke-SqliteQueryJson -DbPath $s5FaceLblDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0])")
                if ($seededCount -ge 1) { break }
            }
            catch { }
            Start-Sleep -Milliseconds 150
        }
        Close-Cleanly -Proc $p5FaceLblSeed -Hwnd $hwndFaceLblSeed
        if ($seededCount -lt 1) {
            throw "[S5] Face-label seed launch did not persist face_label_clip.mp4 in playlist.db within 20s."
        }
        $canonicalFaceSummary = 'Subject 1 (Age 32, Female [91%], East Asian [84%])'
        $canonicalFaceMeta = '{"face_subjects_count":"1","face_subjects_summary":"Subject 1 (Age 32, Female [91%], East Asian [84%])"}'
        [Environment]::SetEnvironmentVariable('UIA_FACE_SUMMARY', $canonicalFaceSummary, 'Process')
        [Environment]::SetEnvironmentVariable('UIA_FACE_META', $canonicalFaceMeta, 'Process')
        try {
            $null = Invoke-SqliteQueryJson -DbPath $s5FaceLblDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); c.execute('UPDATE MediaFiles SET FaceSubjectsSummary=?, Metadata=? WHERE FilePath LIKE ?', (os.environ['UIA_FACE_SUMMARY'], os.environ['UIA_FACE_META'], '%face_label_clip.mp4')); assert c.total_changes >= 1, 'Expected at least 1 MediaFiles row updated'; c.commit(); print('OK')"
        }
        finally {
            [Environment]::SetEnvironmentVariable('UIA_FACE_SUMMARY', $null, 'Process')
            [Environment]::SetEnvironmentVariable('UIA_FACE_META', $null, 'Process')
        }

        $p5FaceLbl = Start-Process -FilePath $resolvedPseudo -PassThru
        $SpawnedProcs.Add($p5FaceLbl)
        $hwndFaceLbl = Wait-UntilReady -Proc $p5FaceLbl -ProfileDir $s5FaceLblProfile -TimeoutSeconds 60
        $main5FaceLbl = [System.Windows.Automation.AutomationElement]::FromHandle($hwndFaceLbl)
        $tableCond5f = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Table)
        $liCond5f = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $txtCond5f = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
        $faceLabelCell = ''
        $flDl = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $flDl) {
            $plTable = $main5FaceLbl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $tableCond5f)
            if ($plTable) {
                $tpObj = $null
                if ($plTable.TryGetCurrentPattern([System.Windows.Automation.TablePattern]::Pattern, [ref]$tpObj)) {
                    $hdrs = @(([System.Windows.Automation.TablePattern]$tpObj).Current.GetColumnHeaders())
                    if ($hdrs.Count -ge 3) {
                        $rows = $plTable.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond5f)
                        foreach ($row in $rows) {
                            if ([string]$row.Current.Name -like '*face_label_clip.mp4*') {
                                $cells = $row.FindAll([System.Windows.Automation.TreeScope]::Children, $txtCond5f)
                                foreach ($cell in $cells) {
                                    $ct = [string]$cell.Current.Name
                                    if ($ct.Contains('32') -and $ct.Contains('91%') -and $ct.Contains('84%')) {
                                        $faceLabelCell = $ct
                                        break
                                    }
                                }
                            }
                            if (-not [string]::IsNullOrWhiteSpace($faceLabelCell)) { break }
                        }
                    }
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($faceLabelCell)) { break }
            Start-Sleep -Milliseconds 150
        }
        Close-Cleanly -Proc $p5FaceLbl -Hwnd $hwndFaceLbl
        if ([string]::IsNullOrWhiteSpace($faceLabelCell)) {
            throw "[S5] Could not locate displayed faceSubjects cell for face_label_clip.mp4 via UIA within 20s."
        }
        $pseudoSegments = [regex]::Matches($faceLabelCell, '\[[^\]]*[\u00C0-\u024F][^\]]*\]')
        if ($pseudoSegments.Count -lt 5) {
            throw "[S5] Expected at least 5 pseudo-localized segments (count, subject, age, gender, ethnicity) in face label cell, found $($pseudoSegments.Count): '$faceLabelCell'."
        }
        foreach ($seg in $pseudoSegments) {
            if (-not (Test-IsPseudoLocalized $seg.Value)) {
                throw "[S5] Face label segment was not pseudo-localized: '$($seg.Value)' in '$faceLabelCell'."
            }
        }
        foreach ($rawLbl in @('1 subject', 'Subject 1', 'Female', 'East Asian', 'Age 32')) {
            if ($faceLabelCell.IndexOf($rawLbl, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "[S5] Displayed face label cell contained raw English '$rawLbl': '$faceLabelCell'."
            }
        }
        $persistedMeta = Invoke-SqliteQueryJson -DbPath $s5FaceLblDb -PythonCode "import json, os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); r=c.execute('SELECT Metadata FROM MediaFiles WHERE FilePath LIKE ?', ('%face_label_clip.mp4',)).fetchone(); print(json.loads(r[0])['face_subjects_summary'])"
        if ($persistedMeta -ne $canonicalFaceSummary) {
            throw "[S5] Stored canonical face summary mutated in playlist.db: '$persistedMeta' (expected '$canonicalFaceSummary')."
        }
        Write-UiaLog "[S5] Face label pseudo-localized: '$faceLabelCell' (canonical DB value preserved)"

        # Session 5f-B: Verify a live MediaScanner probe error renders in pseudo-localized form in the playlist.
        $s5ScanErrProfile = Join-Path $WorkRoot 's5_pseudo_scanerr_profile'
        $s5ScanErrMedia = Join-Path $WorkRoot 's5_pseudo_scanerr_media'
        New-Item -ItemType Directory -Force -Path $s5ScanErrProfile, $s5ScanErrMedia | Out-Null
        $corruptProbeClip = Join-Path $s5ScanErrMedia 'corrupt_probe.mp4'
        [System.IO.File]::WriteAllText($corruptProbeClip, 'NOT_A_VALID_VIDEO_FOR_FFPROBE', $utf8NoBom5f)
        $s5fErrSettings = '{"SettingsVersion":"11","ShowExtendedPlaylistColumns":true,"PlaylistColumnOrderKeys":["filename","probeErrorMessage"],"PlayOnAdd":false}'
        [System.IO.File]::WriteAllText((Join-Path $s5ScanErrProfile 'settings.json'), $s5fErrSettings, $utf8NoBom5f)

        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5ScanErrProfile, 'Process')
        $p5ScanErr = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$corruptProbeClip`"" -PassThru
        $SpawnedProcs.Add($p5ScanErr)
        $hwndScanErr = Wait-UntilReady -Proc $p5ScanErr -ProfileDir $s5ScanErrProfile -TimeoutSeconds 60
        $main5ScanErr = [System.Windows.Automation.AutomationElement]::FromHandle($hwndScanErr)
        $scanErrCell = ''
        $seenErrCells = New-Object 'System.Collections.Generic.List[string]'
        $seDl = [DateTime]::UtcNow.AddSeconds(25)
        while ([DateTime]::UtcNow -lt $seDl) {
            $plTable = $main5ScanErr.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $tableCond5f)
            if ($plTable) {
                $tpObj = $null
                if ($plTable.TryGetCurrentPattern([System.Windows.Automation.TablePattern]::Pattern, [ref]$tpObj)) {
                    $hdrs = @(([System.Windows.Automation.TablePattern]$tpObj).Current.GetColumnHeaders())
                    if ($hdrs.Count -ge 2) {
                        $rows = $plTable.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond5f)
                        foreach ($row in $rows) {
                            if ([string]$row.Current.Name -like '*corrupt_probe.mp4*') {
                                $cells = @($row.FindAll([System.Windows.Automation.TreeScope]::Children, $txtCond5f))
                                if ($cells.Count -ge 2) {
                                    $cand = ([string]$cells[1].Current.Name).Trim()
                                    if (-not [string]::IsNullOrWhiteSpace($cand)) {
                                        $scanErrCell = $cand
                                        break
                                    }
                                }
                                foreach ($cell in $cells) {
                                    $ct = ([string]$cell.Current.Name).Trim()
                                    if (-not [string]::IsNullOrWhiteSpace($ct) -and -not $seenErrCells.Contains($ct)) {
                                        [void]$seenErrCells.Add($ct)
                                    }
                                }
                            }
                            if (-not [string]::IsNullOrWhiteSpace($scanErrCell)) { break }
                        }
                    }
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($scanErrCell)) { break }
            Start-Sleep -Milliseconds 150
        }
        Close-Cleanly -Proc $p5ScanErr -Hwnd $hwndScanErr
        if ([string]::IsNullOrWhiteSpace($scanErrCell)) {
            throw "[S5] Could not locate non-empty pseudo-localized probeErrorMessage cell for corrupt_probe.mp4 within 25s. Other cells seen: [$($seenErrCells -join ' || ')]"
        }
        if (-not (Test-IsPseudoLocalized $scanErrCell)) {
            throw "[S5] Displayed scan error cell was not pseudo-localized: '$scanErrCell'."
        }
        foreach ($rawErr in @('Media probe failed', 'FFProbe failed', 'probe_failed', 'FFprobe is unavailable', 'Media probe timed out', 'File access denied')) {
            if ($scanErrCell.IndexOf($rawErr, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "[S5] Displayed scan error cell contained raw English '$rawErr': '$scanErrCell'."
            }
        }
        Write-UiaLog "[S5] Scan error pseudo-localized: '$scanErrCell'"

        # Session 5g: Verify a failed chapter export shows ONLY the pseudo-localized resource text
        # and writes FFmpeg's raw stderr to Logs\app.log without creating an output file.
        $s5ExpectedResx = Join-Path $WorkRoot 's5_expected.qps-ploc.resx'
        $pseudoScript = Join-Path $repoRoot 'tools\New-PseudoLocaleResx.ps1'
        $neutralResx = Join-Path $repoRoot 'src\MediaPlayer\Resources\Strings.resx'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $pseudoScript -InputResx $neutralResx -OutputResx $s5ExpectedResx
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s5ExpectedResx)) {
            throw "[S5g] Failed to generate expected qps-ploc resx via $pseudoScript."
        }
        [xml]$expectedResxXml = Get-Content -LiteralPath $s5ExpectedResx -Encoding UTF8
        $expectedChapErrNode = $expectedResxXml.root.data | Where-Object { $_.name -eq 'Status_ExportChaptersFailed' } | Select-Object -First 1
        if (-not $expectedChapErrNode -or [string]::IsNullOrWhiteSpace([string]$expectedChapErrNode.value)) {
            throw "[S5g] Missing Status_ExportChaptersFailed in generated pseudo-locale resx."
        }
        $expectedChapErr = [string]$expectedChapErrNode.value

        $s5ChapErrProfile = Join-Path $WorkRoot 's5_pseudo_chaperr_profile'
        $s5ChapErrMedia = Join-Path $WorkRoot 's5_pseudo_chaperr_media'
        New-Item -ItemType Directory -Force -Path $s5ChapErrProfile, $s5ChapErrMedia | Out-Null
        $chapErrClip = Join-Path $s5ChapErrMedia 'chap_err_clip.mp4'
        [System.IO.File]::Copy($SampleVideoPath, $chapErrClip, $true)
        $utf8NoBom5g = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText((Join-Path $s5ChapErrProfile 'settings.json'), '{"SettingsVersion":"11","PlayOnAdd":true,"LoopMode":1}', $utf8NoBom5g)
        $s5ChapErrDb = Join-Path $s5ChapErrProfile 'playlist.db'
        $s5ChapErrFailOut = Join-Path $s5ChapErrMedia 'chap_err_fail.unsupported'

        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s5ChapErrProfile, 'Process')
        $p5ChapErr = Start-Process -FilePath $resolvedPseudo -ArgumentList "`"$chapErrClip`"" -PassThru
        $SpawnedProcs.Add($p5ChapErr)
        $hwndChapErr = Wait-UntilReady -Proc $p5ChapErr -ProfileDir $s5ChapErrProfile -TimeoutSeconds 60
        $main5ChapErr = [System.Windows.Automation.AutomationElement]::FromHandle($hwndChapErr)

        $mediaReady5g = $false
        $mrDl5g = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $mrDl5g) {
            try {
                $mc = [int](Invoke-SqliteQueryJson -DbPath $s5ChapErrDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles').fetchone()[0])")
                if ($mc -ge 1) { $mediaReady5g = $true; break }
            }
            catch { }
            Start-Sleep -Milliseconds 150
        }
        if (-not $mediaReady5g) { throw "[S5g] Media file was not loaded into playlist.db within 20s." }
        Start-Sleep -Milliseconds 1200

        # Add a bookmark using Ctrl+D -> Enter (works under any locale).
        [void][UiaWin32Helper]::SetForegroundWindow($hwndChapErr)
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendCtrlKey(0x44) # Ctrl+D
        $addBmWin5g = $null
        $addBmDl5g = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $addBmDl5g) {
            $addBmWin5g = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5ChapErr.Id) |
                Where-Object { $_.Hwnd -ne $hwndChapErr -and $_.ClassName -ne '#32770' } |
                Select-Object -First 1
            if ($addBmWin5g) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $addBmWin5g) { throw "[S5g] Ctrl+D did not open Add Bookmark dialog within 8s." }
        [void][UiaWin32Helper]::SetForegroundWindow($addBmWin5g.Hwnd)
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendKey(0x0D) # Enter -> save bookmark

        $bmSeeded5g = 0
        $bmDl5g = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $bmDl5g) {
            try {
                $bmSeeded5g = [int](Invoke-SqliteQueryJson -DbPath $s5ChapErrDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM Bookmarks').fetchone()[0])")
                if ($bmSeeded5g -ge 1) { break }
            }
            catch { }
            Start-Sleep -Milliseconds 120
        }
        if ($bmSeeded5g -lt 1) { throw "[S5g] Bookmark was not persisted to playlist.db after Ctrl+D + Enter." }

        # Open Manage Bookmarks (Ctrl+Shift+B) and trigger Export Chapters via AutomationId.
        [void][UiaWin32Helper]::SetForegroundWindow($hwndChapErr)
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B
        $mgrWin5g = $null
        $mgrDl5g = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $mgrDl5g) {
            $mgrWin5g = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5ChapErr.Id) |
                Where-Object { $_.Hwnd -ne $hwndChapErr -and $_.ClassName -ne '#32770' } |
                Select-Object -First 1
            if ($mgrWin5g) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $mgrWin5g) { throw "[S5g] Ctrl+Shift+B did not open Manage Bookmarks dialog within 8s." }
        $mgrEl5g = [System.Windows.Automation.AutomationElement]::FromHandle($mgrWin5g.Hwnd)
        $expBtnCond5g = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
            'ExportChaptersButton')
        $expBtn5g = $null
        $expBtnDl5g = [DateTime]::UtcNow.AddSeconds(6)
        while ([DateTime]::UtcNow -lt $expBtnDl5g) {
            $cand = $mgrEl5g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $expBtnCond5g)
            if ($cand -and $cand.Current.IsEnabled) { $expBtn5g = $cand; break }
            Start-Sleep -Milliseconds 120
        }
        if (-not $expBtn5g) { throw "[S5g] Enabled ExportChaptersButton was not found in Manage Bookmarks within 6s." }

        [void][UiaWin32Helper]::SetForegroundWindow($mgrWin5g.Hwnd)
        $expBtn5g.SetFocus()
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendKey(0x0D) # Enter -> open SaveFileDialog

        $saveDlg5g = $null
        $saveDl5g = [DateTime]::UtcNow.AddSeconds(10)
        while ([DateTime]::UtcNow -lt $saveDl5g) {
            $saveDlg5g = [UiaWin32Helper]::GetVisibleWindowsForProcess($p5ChapErr.Id) |
                Where-Object { $_.ClassName -eq '#32770' } |
                Select-Object -First 1
            if ($saveDlg5g) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $saveDlg5g) { throw "[S5g] Export SaveFileDialog did not open within 10s." }
        # Locate the actual 'File name:' Edit by its pre-populated default text rather than dlg ID 1001,
        # which can match the Address Bar on Vista+/Windows Server 2025 IFileSaveDialog, and type real
        # keystrokes so the shell dialog commits the new path.
        $editHwnd5g = [IntPtr]::Zero
        $editDl5g = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $editDl5g) {
            $editHwnd5g = [UiaWin32Helper]::FindSaveDialogFileNameEdit($saveDlg5g.Hwnd, 'chap_err_clip_chapters')
            if ($editHwnd5g -ne [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($editHwnd5g -eq [IntPtr]::Zero) {
            $childDump5g = [UiaWin32Helper]::GetDialogChildTexts($saveDlg5g.Hwnd) -join ' | '
            throw "[S5g] Could not locate SaveFileDialog 'File name:' Edit containing 'chap_err_clip_chapters' within 8s. Dialog texts: [$childDump5g]"
        }
        $targetText5g = '"' + $s5ChapErrFailOut + '"'
        $editCommitted5g = $false
        $actualEditText5g = ''
        for ($attempt5g = 1; $attempt5g -le 2; $attempt5g++) {
            [void][UiaWin32Helper]::SetForegroundWindow($saveDlg5g.Hwnd)
            Start-Sleep -Milliseconds 80
            [void][UiaWin32Helper]::ClickControlCenter($editHwnd5g)
            Start-Sleep -Milliseconds 80
            [UiaWin32Helper]::SendCtrlKey(0x41) # Ctrl+A
            Start-Sleep -Milliseconds 50
            [UiaWin32Helper]::SendKey(0x08)     # BackSpace
            Start-Sleep -Milliseconds 50
            [UiaWin32Helper]::SendText($targetText5g)
            $verifyDl5g = [DateTime]::UtcNow.AddSeconds(2)
            while ([DateTime]::UtcNow -lt $verifyDl5g) {
                $actualEditText5g = [UiaWin32Helper]::GetControlTextLong($editHwnd5g)
                if ($actualEditText5g.IndexOf('chap_err_fail.unsupported', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    $editCommitted5g = $true
                    break
                }
                Start-Sleep -Milliseconds 80
            }
            if ($editCommitted5g) { break }
        }
        if (-not $editCommitted5g) {
            throw "[S5g] SaveFileDialog 'File name:' Edit did not contain 'chap_err_fail.unsupported' after typing '$targetText5g'. Actual text: '$actualEditText5g'."
        }
        Start-Sleep -Milliseconds 100
        [void][UiaWin32Helper]::SetForegroundWindow($saveDlg5g.Hwnd)
        [UiaWin32Helper]::SendKey(0x0D) # Enter -> Save
        $saveCloseDl5g = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $saveCloseDl5g) {
            if (-not [UiaWin32Helper]::IsWindowVisible($saveDlg5g.Hwnd)) { break }
            Start-Sleep -Milliseconds 100
        }
        if ([UiaWin32Helper]::IsWindowVisible($saveDlg5g.Hwnd)) {
            [void][UiaWin32Helper]::PostMessage($saveDlg5g.Hwnd, [UiaWin32Helper]::WM_COMMAND, [IntPtr][UiaWin32Helper]::IDOK, [UiaWin32Helper]::GetDlgItem($saveDlg5g.Hwnd, [UiaWin32Helper]::IDOK))
        }

        $chapErrStatus = ''
        $seenChapErrStatuses = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        $ceDl5g = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $ceDl5g) {
            if ($p5ChapErr.HasExited) { break }
            foreach ($st in (Get-StatusBarTexts -MainEl $main5ChapErr)) {
                [void]$seenChapErrStatuses.Add($st)
                if (-not (Test-IsPseudoLocalized $st)) {
                    throw "[S5g] Observed NON-pseudo-localized status during failed chapter export: '$st'."
                }
                if ($st -ceq $expectedChapErr) {
                    $chapErrStatus = $st
                    break
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($chapErrStatus)) { break }
            Start-Sleep -Milliseconds 100
        }

        [void][UiaWin32Helper]::SetForegroundWindow($mgrWin5g.Hwnd)
        [UiaWin32Helper]::SendKey(0x1B) # Esc -> close Manage Bookmarks
        Start-Sleep -Milliseconds 200
        Close-Cleanly -Proc $p5ChapErr -Hwnd $hwndChapErr

        if ([string]::IsNullOrWhiteSpace($chapErrStatus)) {
            throw "[S5g] Did not observe expected pseudo-localized Status_ExportChaptersFailed ('$expectedChapErr'). Seen: [$($seenChapErrStatuses -join ' || ')]"
        }
        foreach ($rawTok in @('Could not export', 'ffmpeg', 'Unable to', 'Invalid', 'output format', 'chap_err_fail')) {
            if ($chapErrStatus.IndexOf($rawTok, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "[S5g] Failed chapter export status contained raw text '$rawTok': '$chapErrStatus'."
            }
        }
        if (Test-Path -LiteralPath $s5ChapErrFailOut) {
            throw "[S5g] Failed chapter export unexpectedly created output file '$s5ChapErrFailOut'."
        }
        $chapErrLog = Join-Path $s5ChapErrProfile 'Logs\app.log'
        if (-not (Test-Path -LiteralPath $chapErrLog)) {
            throw "[S5g] Missing app.log at '$chapErrLog'."
        }
        $logText5g = [System.IO.File]::ReadAllText($chapErrLog)
        if ($logText5g.IndexOf('Chapter export failed', [System.StringComparison]::Ordinal) -lt 0 -or
            $logText5g.IndexOf('ffmpeg exit', [System.StringComparison]::Ordinal) -lt 0 -or
            $logText5g.IndexOf('(no stderr)', [System.StringComparison]::Ordinal) -ge 0) {
            throw "[S5g] app.log did not record FFmpeg exit code and non-empty stderr for failed chapter export."
        }
        Write-UiaLog "[S5] Chapter-export failure pseudo-localized: '$chapErrStatus' (FFmpeg stderr verified in app.log)"

        Write-UiaLog "S5_PSEUDO_PASS=True EXIT=0 MAIN_UIA=$($s5Audit.Checked) MAIN_PSEUDO=$mainPseudoOk PIC_SOUND_UIA=$($picControls.Count) PIC_SOUND_PSEUDO=$picPseudoOk SHORTCUTS_PSEUDO=$shortcutsPseudoOk SCAN_PROGRESS_PSEUDO_OK=True COULDNT_PLAY_PSEUDO_OK=True PLAYLIST_OPEN_ERR_PSEUDO_OK=True FACE_SUMMARY_PSEUDO_OK=True FACE_LABEL_PSEUDO_OK=True SCAN_ERROR_PSEUDO_OK=True CHAPTER_EXPORT_ERR_PSEUDO_OK=True CLIPPED=0 OVERLAPPED=0"
        Invoke-TextSize150PseudoSession -PseudoExe $PseudoExe -WorkRoot $WorkRoot -InteractiveTypes $InteractiveTypes -Walker $Walker -SpawnedProcs $SpawnedProcs
    }
    finally {
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_UI_CULTURE', $prevCultureEnv, 'Process')
    }
}

$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("mp_uia_" + [Guid]::NewGuid().ToString('N'))
$s1Profile = Join-Path $workRoot 's1_profile'
$s2Profile = Join-Path $workRoot 's2_profile'
$s3Profile = Join-Path $workRoot 's3_profile'
$s4Profile = Join-Path $workRoot 's4_profile'
$sampleDir = Join-Path $workRoot 'sample'
$sampleVideo = Join-Path $sampleDir 'uia_studio_sample.mp4'
$chapterMeta = Join-Path $sampleDir 'uia_chapters.meta'
$chapterVideo = Join-Path $sampleDir 'uia_three_chapters.mkv'
$spawnedProcs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]

New-Item -ItemType Directory -Force -Path $s1Profile, $s2Profile, $s3Profile, $s4Profile, $sampleDir | Out-Null

$prevDataDir = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', 'Process')
$prevForceHc = [Environment]::GetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', 'Process')
try {
    if ($OnlySession -eq '5h') {
        if ([string]::IsNullOrWhiteSpace($PseudoLocaleExePath)) {
            throw "Session 5h requires -PseudoLocaleExePath."
        }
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
        Invoke-TextSize150PseudoSession -PseudoExe $PseudoLocaleExePath -WorkRoot $workRoot -InteractiveTypes $interactiveTypes -Walker $walker -SpawnedProcs $spawnedProcs
        Write-UiaLog "SESSION5H_ONLY_PASS=True"
        return
    }
    if ($PseudoLocaleOnly) {
        if ([string]::IsNullOrWhiteSpace($PseudoLocaleExePath)) {
            throw "-PseudoLocaleExePath is required when -PseudoLocaleOnly is specified."
        }
        Write-UiaLog "Generating 4s H.264 synthetic sample video from $PortraitSourcePath..."
        & $ffmpegCmd.Source -y -hide_banner -loglevel error -loop 1 -i $PortraitSourcePath -vf $CropFilter -t 4 -r 10 -c:v libx264 -pix_fmt yuv420p $sampleVideo
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $sampleVideo)) {
            throw "ffmpeg failed to generate sample video at $sampleVideo."
        }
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
        Invoke-PseudoLocaleSession -PseudoExe $PseudoLocaleExePath -WorkRoot $workRoot -InteractiveTypes $interactiveTypes -Walker $walker -SpawnedProcs $spawnedProcs -SampleVideoPath $sampleVideo
        Write-UiaLog "ALL_UIA_CHECKS_PASSED=True"
        return
    }
    if (-not $OnlySession) {
        Write-UiaLog "Generating 4s H.264 synthetic sample video from $PortraitSourcePath..."
        & $ffmpegCmd.Source -y -hide_banner -loglevel error -loop 1 -i $PortraitSourcePath -vf $CropFilter -t 4 -r 10 -c:v libx264 -pix_fmt yuv420p $sampleVideo
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $sampleVideo)) {
            throw "ffmpeg failed to generate sample video at $sampleVideo."
        }
    }

    if (-not $OnlySession -or $OnlySession -eq '4d') {
        Write-UiaLog "Generating 24s three-chapter MKV clip..."
        $metaText = ";FFMETADATA1`n[CHAPTER]`nTIMEBASE=1/1000`nSTART=0`nEND=8000`ntitle=Intro`n[CHAPTER]`nTIMEBASE=1/1000`nSTART=8000`nEND=16000`ntitle=Middle`n[CHAPTER]`nTIMEBASE=1/1000`nSTART=16000`nEND=24000`ntitle=Finale`n"
        [System.IO.File]::WriteAllText($chapterMeta, $metaText, (New-Object System.Text.UTF8Encoding($false)))
        & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=160x120:rate=5:duration=24' -f lavfi -i 'anullsrc=r=44100:cl=mono' -f ffmetadata -i $chapterMeta -map 0:v -map 1:a -map_metadata 2 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 5 -keyint_min 5 -c:a aac -shortest $chapterVideo
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $chapterVideo)) {
            throw "ffmpeg failed to generate 3-chapter clip at $chapterVideo."
        }
    }

    if ($OnlySession -eq '4d') {
        Write-UiaLog "Initializing fresh schema playlist.db for session 4d..."
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s1Profile, 'Process')
        $pSeed4d = Start-Process -FilePath $resolvedExe -PassThru
        $spawnedProcs.Add($pSeed4d)
        $hwndSeed4d = Wait-UntilReady -Proc $pSeed4d -ProfileDir $s1Profile -TimeoutSeconds 60
        Close-Cleanly -Proc $pSeed4d -Hwnd $hwndSeed4d
    }
    elseif (-not $OnlySession) {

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
    $s1Audit = Get-MainWindowAudit -MainEl $main1 -Walker $walker -InteractiveTypes $interactiveTypes -SessionLabel 'S1'
    $checked = $s1Audit.Checked
    $seekSliderFound = $s1Audit.SeekFound
    $seekPatterns = $s1Audit.SeekPatterns
    $s1Focus = Assert-MainWindowFocusAll -WindowHwnd $hwnd1 -ProcessId $p1.Id -Walker $walker -ByName $s1Audit.ByName -Summary $s1Audit.Summary -Elements $s1Audit.Elements -SessionLabel 'S1'
    $playEl = $s1Audit.ByName['Play'] | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button } | Select-Object -First 1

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
    foreach ($toolMenuName in @('Frame Step', 'Frame Step Back', 'Save Still Frame', 'Set Still Frame Folder...', 'A-B Repeat', 'Timing & Delay', 'Bookmarks', 'Subtitles', 'Deinterlace')) {
        $tm = Find-MenuItemInProcess -MainEl $main1 -TopMenuItem $playbackTop -MainHwnd $hwnd1 -ProcessId $p1.Id -TargetName $toolMenuName
        if (-not $tm -or -not $tm.Current.IsEnabled -or -not $tm.Current.IsKeyboardFocusable) {
            throw "Playback > '$toolMenuName' missing, disabled, or not keyboard focusable."
        }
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
        throw "Failed to focus 'Play' button inside MainForm before opening Playback submenus (fg=$([UiaWin32Helper]::GetForegroundWindow()), expected=$hwnd1)."
    }

    # Open all three 1.7.0 Playback submenus by keyboard and verify every sub-item is enabled and focusable.
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd1 -PidVal $p1.Id -MainEl $main1 -SubmenuName 'A-B Repeat' -ExpectedChildNames @('Mark A', 'Mark B', 'Clear A-B Repeat') -SessionLabel 'S1'
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd1 -PidVal $p1.Id -MainEl $main1 -SubmenuName 'Timing & Delay' -ExpectedChildNames @('Subtitle Delay -50 ms', 'Subtitle Delay +50 ms', 'Audio Delay -50 ms', 'Audio Delay +50 ms', 'Reset Delays') -SessionLabel 'S1'
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd1 -PidVal $p1.Id -MainEl $main1 -SubmenuName 'Subtitles' -ExpectedChildNames @('Auto-Load Sidecar Subtitles', 'Extra Subtitle Folders...') -ExpectedDisabledChildNames @('Load Subtitle File...') -SessionLabel 'S1'
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd1 -PidVal $p1.Id -MainEl $main1 -SubmenuName 'Deinterlace' -ExpectedChildNames @('Off', 'Auto', 'Blend', 'Bob', 'Yadif', 'Yadif 2x') -SessionLabel 'S1'
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd1 -PidVal $p1.Id -MainEl $main1 -SubmenuName 'Bookmarks' -ExpectedChildNames @('Show Seek Bar Bookmark Ticks') -ExpectedDisabledChildNames @('Add Bookmark...', 'Manage Bookmarks...', 'Next Bookmark', 'Previous Bookmark', 'Export Bookmarks as Chapters...') -SessionLabel 'S1'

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

    # Open Picture & Sound dialog via keyboard (Ctrl+E), verify all 25 controls + focus + Esc close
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
        'Crop preset',
        'Zoom to fill',
        'Deinterlace mode',
        'Subtitle size, in steps of 10 percent',
        'Subtitle color',
        'Behind the subtitle text',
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
    $picSoundFocusCount = 0
    $tabReachedControls = @('Crop preset', 'Zoom to fill', 'Deinterlace mode')
    $tabReachedVerified = New-Object System.Collections.Generic.List[string]
    foreach ($fn in $requiredPicSoundControls) {
        $ft = $picSoundFocusables[$fn]
        [void][UiaWin32Helper]::SetForegroundWindow($picDlgWin.Hwnd)
        if ($tabReachedControls -contains $fn) {
            # Reach the 1.6.0 controls strictly with Tab (never SetFocus).
            [UiaWin32Helper]::SendKey(0x09) # VK_TAB
        }
        else {
            $ft.SetFocus()
        }
        $fDeadline = (Get-Date).AddMilliseconds(2000)
        $landed = $null
        while ((Get-Date) -lt $fDeadline) {
            $landed = Test-FocusInSubtree -Target $ft -ControlWalker $walker -ProcessId $p1.Id -ExpectedName $fn
            if ($landed) { break }
            Start-Sleep -Milliseconds 25
        }
        if (-not $landed) {
            $method = if ($tabReachedControls -contains $fn) { 'Tab' } else { 'SetFocus' }
            $actualDesc = '<null>'
            try {
                $cur = [System.Windows.Automation.AutomationElement]::FocusedElement
                if ($cur) { $actualDesc = "$($cur.Current.Name) [$($cur.Current.ControlType.ProgrammaticName)]" }
            }
            catch { }
            throw "Focus did not land on Picture & Sound control '$fn' via $method (FocusedElement=$actualDesc)."
        }
        if ($tabReachedControls -contains $fn) {
            $tabReachedVerified.Add($fn)
            Write-UiaLog "[S1] Reached Picture & Sound control '$fn' via Tab"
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

    # Verify keyboard column reordering: move 'Duration' right two places (1 via View > Columns > Move Column Right, 1 via Ctrl+Shift+Right), then verify persistence across restart.
    $initialHeaders = Get-PlaylistColumnHeaderNames -MainEl $main1
    $expectedInitial = @('Display Name', 'Duration', 'Resolution', 'Has Audio')
    if (($initialHeaders[0..3] -join '|') -ne ($expectedInitial -join '|')) {
        throw "[S1] Unexpected initial playlist column headers: '$($initialHeaders[0..3] -join ', ')' (expected '$($expectedInitial -join ', ')')."
    }
    Write-UiaLog "[S1] Initial playlist columns: $($initialHeaders[0..3] -join ', ')"

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd1)
    $playEl.SetFocus()
    $playFocusDeadline = (Get-Date).AddMilliseconds(1500)
    $playFocused = $null
    while ((Get-Date) -lt $playFocusDeadline) {
        $playFocused = Test-FocusInSubtree -Target $playEl -ControlWalker $walker -ProcessId $p1.Id -ExpectedName 'Play'
        if ($playFocused) { break }
        Start-Sleep -Milliseconds 25
    }
    if (-not $playFocused) {
        throw "[S1] Failed to focus 'Play' button before Alt+V column reorder."
    }
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 60
    [UiaWin32Helper]::SendAltKey(0x56) # Alt+V -> View menu

    $viewPopup = $null
    $vDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $vDl) {
        $popups = Get-PopupMenuItems -MainHwnd $hwnd1 -ProcessId $p1.Id -ExcludeHwnds $null
        $viewPopup = $popups | Where-Object { $_.Names -contains 'Columns' } | Select-Object -First 1
        if ($viewPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $viewPopup) {
        throw "[S1] Alt+V did not open View dropdown containing 'Columns'."
    }
    $colsIdx = -1
    for ($i = 0; $i -lt $viewPopup.Names.Count; $i++) {
        if ($viewPopup.Names[$i] -eq 'Columns') { $colsIdx = $i; break }
    }
    for ($k = 0; $k -lt 20; $k++) {
        if ($viewPopup.Elements[$colsIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $viewPopup.Elements[$colsIdx] -ExpectedName 'Columns' -ProcessId $p1.Id -SessionLabel 'S1' -ActionLabel 'Right arrow'
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT

    $exclCols = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$exclCols.Add($viewPopup.Hwnd)
    $colsPopup = $null
    $cDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $cDl) {
        $popups = @(Get-PopupMenuItems -MainHwnd $hwnd1 -ProcessId $p1.Id -ExcludeHwnds $exclCols)
        $colsPopup = $popups | Where-Object { $_.Names -contains 'Move Column Right' -and $_.Names -contains 'Move Column Left' } | Select-Object -First 1
        if ($colsPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $colsPopup) {
        throw "[S1] Right arrow on 'View > Columns' did not open submenu containing 'Move Column Left' and 'Move Column Right'."
    }
    foreach ($reqMoveName in @('Move Column Left', 'Move Column Right')) {
        $mIdx = $colsPopup.Names.IndexOf($reqMoveName)
        if ($mIdx -lt 0 -or -not $colsPopup.Elements[$mIdx].Current.IsEnabled -or -not $colsPopup.Elements[$mIdx].Current.IsKeyboardFocusable) {
            throw "[S1] 'View > Columns > $reqMoveName' missing, disabled, or not keyboard focusable."
        }
    }

    $mrIdx = $colsPopup.Names.IndexOf('Move Column Right')
    for ($k = 0; $k -lt 10; $k++) {
        if ($colsPopup.Elements[$mrIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $colsPopup.Elements[$mrIdx] -ExpectedName 'Move Column Right' -ProcessId $p1.Id -SessionLabel 'S1' -ActionLabel 'Right arrow'
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT

    $exclMove = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$exclMove.Add($viewPopup.Hwnd)
    [void]$exclMove.Add($colsPopup.Hwnd)
    $mrPopup = $null
    $mrDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $mrDl) {
        $popups = @(Get-PopupMenuItems -MainHwnd $hwnd1 -ProcessId $p1.Id -ExcludeHwnds $exclMove)
        $mrPopup = $popups | Where-Object { $_.Names -contains 'Duration' -and $_.Names -contains 'Display Name' -and $_.Names -contains 'Probe Error' } | Select-Object -First 1
        if ($mrPopup) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mrPopup) {
        throw "[S1] Right arrow on 'View > Columns > Move Column Right' did not open column submenu."
    }
    foreach ($enCol in @('Display Name', 'Duration')) {
        $ecIdx = $mrPopup.Names.IndexOf($enCol)
        if ($ecIdx -lt 0 -or -not $mrPopup.Elements[$ecIdx].Current.IsEnabled -or -not $mrPopup.Elements[$ecIdx].Current.IsKeyboardFocusable) {
            throw "[S1] 'Move Column Right > $enCol' should be enabled and focusable."
        }
    }
    $probeIdx = $mrPopup.Names.IndexOf('Probe Error')
    if ($probeIdx -lt 0 -or $mrPopup.Elements[$probeIdx].Current.IsEnabled) {
        throw "[S1] 'Move Column Right > Probe Error' (rightmost) should be disabled."
    }

    $durIdx = $mrPopup.Names.IndexOf('Duration')
    for ($k = 0; $k -lt 10; $k++) {
        if ($mrPopup.Elements[$durIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $mrPopup.Elements[$durIdx] -ExpectedName 'Duration' -ProcessId $p1.Id -SessionLabel 'S1' -ActionLabel 'Enter'
    [UiaWin32Helper]::SendKey(0x0D) # VK_RETURN

    $expectedAfter1 = @('Display Name', 'Resolution', 'Duration', 'Has Audio')
    $after1Headers = $null
    $h1Dl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $h1Dl) {
        try {
            $cand = Get-PlaylistColumnHeaderNames -MainEl $main1
            if (($cand[0..3] -join '|') -eq ($expectedAfter1 -join '|')) {
                $after1Headers = $cand
                break
            }
            $after1Headers = $cand
        }
        catch { }
        Start-Sleep -Milliseconds 100
    }
    if (-not $after1Headers -or ($after1Headers[0..3] -join '|') -ne ($expectedAfter1 -join '|')) {
        $got = if ($after1Headers) { $after1Headers[0..3] -join ', ' } else { '<none>' }
        throw "[S1] After 'Move Column Right > Duration', expected '$($expectedAfter1 -join ', ')', got '$got'."
    }
    Write-UiaLog "[S1] Columns after menu move 1: $($after1Headers[0..3] -join ', ')"

    Start-Sleep -Milliseconds 150
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd1)
    $playEl.SetFocus()
    $playFocusDeadline = (Get-Date).AddMilliseconds(1500)
    $playFocused = $null
    while ((Get-Date) -lt $playFocusDeadline) {
        $playFocused = Test-FocusInSubtree -Target $playEl -ControlWalker $walker -ProcessId $p1.Id -ExpectedName 'Play'
        if ($playFocused) { break }
        Start-Sleep -Milliseconds 25
    }
    if (-not $playFocused) {
        throw "[S1] Failed to focus 'Play' button before Ctrl+Shift+Right."
    }
    [UiaWin32Helper]::SendCtrlShiftKey(0x27) # Ctrl+Shift+Right

    $expectedAfter2 = @('Display Name', 'Resolution', 'Has Audio', 'Duration')
    $after2Headers = $null
    $h2Dl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $h2Dl) {
        try {
            $cand = Get-PlaylistColumnHeaderNames -MainEl $main1
            if (($cand[0..3] -join '|') -eq ($expectedAfter2 -join '|')) {
                $after2Headers = $cand
                break
            }
            $after2Headers = $cand
        }
        catch { }
        Start-Sleep -Milliseconds 100
    }
    if (-not $after2Headers -or ($after2Headers[0..3] -join '|') -ne ($expectedAfter2 -join '|')) {
        $got = if ($after2Headers) { $after2Headers[0..3] -join ', ' } else { '<none>' }
        throw "[S1] After Ctrl+Shift+Right, expected '$($expectedAfter2 -join ', ')', got '$got'."
    }
    Write-UiaLog "[S1] Columns after Ctrl+Shift+Right move 2: $($after2Headers[0..3] -join ', ')"

    # Verify Volume slider UIA HelpText updates via keyboard steps (100% -> 45%) and Mute (M)
    $volEl = $s1Audit.ByName['Volume'] | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Slider } | Select-Object -First 1
    if (-not $volEl) {
        throw "[S1] Could not find 'Volume' Slider element in UIA tree."
    }
    $playlistFocusEl = $s1Audit.ByName['Playlist'] | Select-Object -First 1
    if (-not $playlistFocusEl) {
        throw "[S1] Could not find 'Playlist' element in UIA tree for Ctrl+Down volume steps."
    }
    $volHelpInit = [string]$volEl.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::HelpTextProperty)
    if ($volHelpInit -ne 'Volume 100%') {
        throw "[S1] Expected initial Volume UIA HelpText 'Volume 100%', got '$volHelpInit'."
    }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd1)
    $playlistFocusEl.SetFocus()
    $plFocusDl = (Get-Date).AddMilliseconds(1500)
    $plFocused = $null
    while ((Get-Date) -lt $plFocusDl) {
        $plFocused = Test-FocusInSubtree -Target $playlistFocusEl -ControlWalker $walker -ProcessId $p1.Id -ExpectedName 'Playlist'
        if ($plFocused) { break }
        Start-Sleep -Milliseconds 25
    }
    if (-not $plFocused) {
        throw "[S1] Failed to focus 'Playlist' before sending Ctrl+Down volume steps."
    }
    for ($step = 0; $step -lt 11; $step++) {
        [UiaWin32Helper]::SendCtrlKey(0x28) # Ctrl+Down (-5% each: 100 -> 45)
        Start-Sleep -Milliseconds 60
    }
    $volHelp45 = ''
    $v45Dl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $v45Dl) {
        $volHelp45 = [string]$volEl.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::HelpTextProperty)
        if ($volHelp45 -eq 'Volume 45%') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($volHelp45 -ne 'Volume 45%' -or -not $volHelp45.Contains('45%')) {
        throw "[S1] Expected Volume UIA HelpText 'Volume 45%' after 11x Ctrl+Down, got '$volHelp45'."
    }
    [UiaWin32Helper]::SendKey(0x4D) # M -> Mute
    $volHelpMuted = ''
    $vmDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $vmDl) {
        $volHelpMuted = [string]$volEl.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::HelpTextProperty)
        if ($volHelpMuted -eq 'Muted') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($volHelpMuted -ne 'Muted') {
        throw "[S1] Expected Volume UIA HelpText 'Muted' after M, got '$volHelpMuted'."
    }
    [UiaWin32Helper]::SendKey(0x4D) # M -> Unmute
    $volHelpUnmuted = ''
    $vuDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $vuDl) {
        $volHelpUnmuted = [string]$volEl.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::HelpTextProperty)
        if ($volHelpUnmuted -eq 'Volume 45%') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($volHelpUnmuted -ne 'Volume 45%') {
        throw "[S1] Expected Volume UIA HelpText 'Volume 45%' after unmuting with M, got '$volHelpUnmuted'."
    }
    Write-UiaLog "[S1] Volume UIA HelpText verified: 'Volume 100%' -> 'Volume 45%' -> 'Muted' -> 'Volume 45%'"

    Close-Cleanly -Proc $p1 -Hwnd $hwnd1

    $s1DbPath = Join-Path $s1Profile 'playlist.db'
    $s1SettingsPath = Join-Path $s1Profile 'settings.json'
    $s1ModelsDir = Join-Path $s1Profile 'Models'
    if (-not (Test-Path $s1SettingsPath)) {
        throw "Expected settings.json after clean exit at $s1SettingsPath."
    }

    $userVer = [int](Invoke-SqliteQueryJson -DbPath $s1DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('PRAGMA user_version').fetchone()[0])")
    if ($userVer -ne 11) {
        throw "Expected playlist.db user_version == 11, got $userVer."
    }
    $posTableExists = [int](Invoke-SqliteQueryJson -DbPath $s1DbPath -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM sqlite_master WHERE type=? AND name IN (?, ?, ?, ?, ?)', ('table', 'PlaybackPositions', 'Bookmarks', 'MediaTrackPreferences', 'WatchHistory', 'OwnOrder')).fetchone()[0])")
    if ($posTableExists -ne 5) {
        throw "Expected PlaybackPositions, Bookmarks, MediaTrackPreferences, WatchHistory, and OwnOrder tables in playlist.db (found $posTableExists)."
    }

    $s1Settings = Get-Content -Path $s1SettingsPath -Encoding UTF8 | ConvertFrom-Json
    if ([string]$s1Settings.SettingsVersion -ne '11') {
        throw "Expected SettingsVersion == '11', got '$($s1Settings.SettingsVersion)'."
    }
    if ($s1Settings.ShowSeekBarBookmarkTicks -ne $true) {
        throw "Expected ShowSeekBarBookmarkTicks=true on fresh first run."
    }
    if ($s1Settings.ResumePlayback -ne $true) {
        throw "Expected ResumePlayback=true on fresh first run."
    }
    if ($s1Settings.FaceAnalysisEnabled -ne $false -or $s1Settings.FaceAnalysisConsentAccepted -ne $false) {
        throw "Expected FaceAnalysisEnabled=false and FaceAnalysisConsentAccepted=false on fresh first run."
    }
    $expectedSavedKeys = @('displayName', 'resolution', 'hasAudio', 'duration')
    $actualSavedKeys = @($s1Settings.PlaylistColumnOrderKeys)
    if ($actualSavedKeys.Count -lt 4 -or ($actualSavedKeys[0..3] -join '|') -ne ($expectedSavedKeys -join '|')) {
        throw "[S1] Persisted PlaylistColumnOrderKeys mismatch: expected '$($expectedSavedKeys -join ', ')', got '$($actualSavedKeys[0..3] -join ', ')'."
    }

    # Relaunch with the same profile and verify reordered columns survive restart
    Write-UiaLog "[S1] Relaunching with same profile to verify column order persistence..."
    $p1b = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p1b)
    $hwnd1b = Wait-UntilReady -Proc $p1b -ProfileDir $s1Profile -TimeoutSeconds 60 -MinReadyCount 2
    $main1b = Get-MainAutomationElement -Hwnd $hwnd1b -ProcessId $p1b.Id
    $restartedHeaders = Get-PlaylistColumnHeaderNames -MainEl $main1b
    if (($restartedHeaders[0..3] -join '|') -ne ($expectedAfter2 -join '|')) {
        throw "[S1] After restart, expected playlist columns '$($expectedAfter2 -join ', ')', got '$($restartedHeaders[0..3] -join ', ')'."
    }
    Write-UiaLog "[S1] Columns survived restart: $($restartedHeaders[0..3] -join ', ')"
    Close-Cleanly -Proc $p1b -Hwnd $hwnd1b

    $modelsCount = if (Test-Path $s1ModelsDir) { (Get-ChildItem -Path $s1ModelsDir -File).Count } else { 0 }
    if ($modelsCount -ne 0) {
        throw "Expected 0 model downloads on first run without consent, found $modelsCount file(s)."
    }

    Write-UiaLog "S1_PASS=True EXIT=0 USER_VER=$userVer SETTINGS_VER=$($s1Settings.SettingsVersion) RESUME=$($s1Settings.ResumePlayback) CONSENT=$($s1Settings.FaceAnalysisConsentAccepted) FACE_ON=$($s1Settings.FaceAnalysisEnabled) MODELS_COUNT=$modelsCount UIA_CHECKED=$checked UIA_EXCLUDED=$($s1Audit.ExcludedCount) UIA_UNNAMED=0 FOCUS_VERIFIED=$($s1Focus.Verified) FOCUS_TOTAL=$($s1Focus.Total) PIC_SOUND_UIA=$($requiredPicSoundControls.Count) PIC_SOUND_FOCUS=$picSoundFocusCount PIC_SOUND_TAB_160=True PLAYBACK_SUBMENUS_OK=True COL_REORDER_KB_OK=True VOLUME_UIA_OK=True SEEK_SLIDER=$seekSliderFound SEEK_PATTERNS=$seekPatterns"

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

function Set-SeekAtZeroStoppedForAudit {
    param(
        [System.Windows.Automation.AutomationElement]$MainEl,
        [string]$SessionLabel
    )
    $stopCond  = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')
    $pauseCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Pause')
    $seekCond  = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
    $decCond   = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Large decrease')

    $invokeStop = {
        $stopBtn = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $stopCond)
        if ($stopBtn) {
            try {
                $inv = $stopBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
                $tStop = [UiaWin32Helper]::InvokeElementAsync([System.Windows.Automation.InvokePattern]$inv)
                [void]$tStop.Wait(2000)
            } catch { }
        }
    }

    Write-UiaLog "[$SessionLabel] Stabilizing Seek at 0 (stopping playback)..."
    & $invokeStop
    $seekEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond)
    if (-not $seekEl) {
        throw "[$SessionLabel] Could not find Seek slider while stabilizing for audit."
    }

    $dl = [DateTime]::UtcNow.AddSeconds(10)
    $lastStop = [DateTime]::UtcNow
    $lastValNum = -1.0
    $lastHasLargeDec = $false
    $lastHasPause = $false
    while ([DateTime]::UtcNow -lt $dl) {
        $valNum = -1.0
        try {
            $vp = $seekEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            [void][double]::TryParse([string]$vp.Current.Value, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$valNum)
        } catch { }
        $largeDec = $seekEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $decCond)
        $pauseBtn = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $pauseCond)
        $lastValNum = $valNum
        $lastHasLargeDec = [bool]$largeDec
        $lastHasPause = [bool]$pauseBtn
        if ($valNum -le 0.0 -and -not $largeDec -and -not $pauseBtn) {
            Start-Sleep -Milliseconds 180
            $largeDec2 = $seekEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $decCond)
            $pauseBtn2 = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $pauseCond)
            $valNum2 = -1.0
            try {
                $vp2 = $seekEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
                [void][double]::TryParse([string]$vp2.Current.Value, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$valNum2)
            } catch { }
            if ($valNum2 -le 0.0 -and -not $largeDec2 -and -not $pauseBtn2) {
                Write-UiaLog "[$SessionLabel] Stabilized Seek at 0 (stopped; Play button shown; no 'Large decrease' child)."
                return
            }
        }
        if (([DateTime]::UtcNow - $lastStop).TotalMilliseconds -ge 2000) {
            & $invokeStop
            $lastStop = [DateTime]::UtcNow
        }
        Start-Sleep -Milliseconds 120
    }
    throw "[$SessionLabel] Timed out waiting for Seek to settle at 0 without 'Large decrease' child (seek=$lastValNum, hasLargeDec=$lastHasLargeDec, hasPause=$lastHasPause)."
}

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

    Set-SeekAtZeroStoppedForAudit -MainEl $main2 -SessionLabel 'S2'
    $s2Audit = Get-MainWindowAudit -MainEl $main2 -Walker $walker -InteractiveTypes $interactiveTypes -SessionLabel 'S2'
    $s2Focus = Assert-MainWindowFocusAll -WindowHwnd $hwnd2 -ProcessId $p2.Id -Walker $walker -ByName $s2Audit.ByName -Summary $s2Audit.Summary -Elements $s2Audit.Elements -SessionLabel 'S2'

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
    Write-UiaLog "S2_PASS=True EXIT=0 UIA_CHECKED=$($s2Audit.Checked) UIA_EXCLUDED=$($s2Audit.ExcludedCount) UIA_UNNAMED=0 FOCUS_VERIFIED=$($s2Focus.Verified) FOCUS_TOTAL=$($s2Focus.Total) MEDIA_ADD=$mediaCount SUBJ_DECLINE=$subjAfterDecline SUBJ_SCAN=$subjAfterScan HAS_MPDP=True DPAPI_PREFIX=$dpapiPrefix MODELS=$($downloadedModels -join ',') MEDIA_AFTER_CLEAR_PL=$mediaAfterClearPl SUBJ_AFTER_CLEAR_PL=$subjAfterClearPl SUBJ_AFTER_CLEAR_FACE=$subjAfterClearFace VFS_AFTER_CLEAR_FACE=$vfsAfterClearFace"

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
    $s3Audit = Get-MainWindowAudit -MainEl $main3 -Walker $walker -InteractiveTypes $interactiveTypes -SessionLabel 'S3'
    $s3Focus = Assert-MainWindowFocusAll -WindowHwnd $hwnd3 -ProcessId $p3.Id -Walker $walker -ByName $s3Audit.ByName -Summary $s3Audit.Summary -Elements $s3Audit.Elements -SessionLabel 'S3'

    Close-Cleanly -Proc $p3 -Hwnd $hwnd3
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_FORCE_HIGH_CONTRAST', $null, 'Process')
    Write-UiaLog "S3_HC_PASS=True EXIT=0 UIA_CHECKED=$($s3Audit.Checked) UIA_EXCLUDED=$($s3Audit.ExcludedCount) UIA_UNNAMED=0 SEEK_SLIDER=$($s3Audit.SeekFound) FOCUS_VERIFIED=$($s3Focus.Verified) FOCUS_TOTAL=$($s3Focus.Total)"

    # ================================================================
    # Session 4: Three-chapter clip — keyboard Chapters menu (list, next, previous)
    # ================================================================
    Write-UiaLog "Starting Session 4 (three-chapter clip) with MEDIAPLAYER_DATA_DIR=$s4Profile"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4Profile, 'Process')
    $p4 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$chapterVideo`"" -PassThru
    $spawnedProcs.Add($p4)

    $hwnd4 = Wait-UntilReady -Proc $p4 -ProfileDir $s4Profile -TimeoutSeconds 60
    $main4 = Get-MainAutomationElement -Hwnd $hwnd4 -ProcessId $p4.Id

    # Wait for playback duration to report >= 20s and chapters to be indexed.
    $s4ReadyDeadline = [DateTime]::UtcNow.AddSeconds(20)
    $s4Time = $null
    while ([DateTime]::UtcNow -lt $s4ReadyDeadline) {
        $s4Time = Get-ElapsedSecondsFromUi -MainEl $main4
        if ($s4Time.Duration -ge 20) { break }
        Start-Sleep -Milliseconds 250
    }
    if (-not $s4Time -or $s4Time.Duration -lt 20) {
        throw "[S4] Three-chapter clip did not report expected duration >= 20s (raw='$($s4Time.Raw)')."
    }

    # Stop playback and wait for Seek to return to 0 so Win32 msctls_trackbar32 exposes a
    # deterministic single page-step button ('Large increase') rather than racing against playback.
    Set-SeekAtZeroStoppedForAudit -MainEl $main4 -SessionLabel 'S4'
    $s4Audit = Get-MainWindowAudit -MainEl $main4 -Walker $walker -InteractiveTypes $interactiveTypes -SessionLabel 'S4'
    $s4Focus = Assert-MainWindowFocusAll -WindowHwnd $hwnd4 -ProcessId $p4.Id -Walker $walker -ByName $s4Audit.ByName -Summary $s4Audit.Summary -Elements $s4Audit.Elements -SessionLabel 'S4'

    # Restart playback of the 3-chapter clip and confirm duration >= 20s before chapter checks.
    $playBtn4 = $main4.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Play')))
    if (-not $playBtn4) { throw "[S4] Could not find 'Play' button to resume chapter clip after audit." }
    $tPlay4 = [UiaWin32Helper]::InvokeElementAsync([System.Windows.Automation.InvokePattern]$playBtn4.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern))
    [void]$tPlay4.Wait(3000)
    $s4ResumeDeadline = [DateTime]::UtcNow.AddSeconds(20)
    $s4Time = $null
    while ([DateTime]::UtcNow -lt $s4ResumeDeadline) {
        $s4Time = Get-ElapsedSecondsFromUi -MainEl $main4
        if ($s4Time.Duration -ge 20) { break }
        Start-Sleep -Milliseconds 250
    }
    if (-not $s4Time -or $s4Time.Duration -lt 20) {
        throw "[S4] Three-chapter clip did not report duration >= 20s after resuming playback (raw='$($s4Time.Raw)')."
    }

    function Open-ChaptersSubmenuByKeyboard {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl)
        $playBtn = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
        if ($playBtn) {
            [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
            try { $playBtn.SetFocus() } catch { }
            Start-Sleep -Milliseconds 60
        }
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> Playback menu

        $pbPopup = $null
        $dl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $dl) {
            $popups = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null
            $pbPopup = $popups | Where-Object { $_.Names -contains 'Chapters' } | Select-Object -First 1
            if ($pbPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $pbPopup) {
            throw "[S4] Alt+P did not open Playback dropdown containing 'Chapters'."
        }

        $chapIdx = -1
        for ($i = 0; $i -lt $pbPopup.Names.Count; $i++) {
            if ($pbPopup.Names[$i] -eq 'Chapters') { $chapIdx = $i; break }
        }
        for ($k = 0; $k -lt 30; $k++) {
            if ($pbPopup.Elements[$chapIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 50
        }
        Assert-MenuItemFocused -TargetEl $pbPopup.Elements[$chapIdx] -ExpectedName 'Chapters' -ProcessId $PidVal -SessionLabel 'S4' -ActionLabel 'Right arrow'
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT

        $exclude = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$exclude.Add($pbPopup.Hwnd)
        $subPopup = $null
        $subDl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $subDl) {
            $popups = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $exclude)
            $subPopup = $popups | Where-Object { $_.Names -contains 'Next Chapter' } | Select-Object -First 1
            if ($subPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $subPopup) {
            $allPops = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null | ForEach-Object { "$($_.Hwnd):[$($_.Names -join ',')]" })
            throw "[S4] Right arrow on 'Chapters' did not open Chapters submenu (pb=$($pbPopup.Hwnd), popups=[$($allPops -join '; ')])."
        }
        return $subPopup
    }

    function Invoke-SubmenuItemByKeyboard {
        param([object]$SubPopup, [string]$MatchPattern)
        $targetIdx = -1
        for ($i = 0; $i -lt $SubPopup.Names.Count; $i++) {
            if ($SubPopup.Names[$i] -like $MatchPattern) { $targetIdx = $i; break }
        }
        if ($targetIdx -lt 0) {
            throw "[S4] Chapters submenu item matching '$MatchPattern' not found (items: $($SubPopup.Names -join ', '))."
        }
        if (-not $SubPopup.Elements[$targetIdx].Current.IsEnabled) {
            throw "[S4] Chapters submenu item '$($SubPopup.Names[$targetIdx])' is disabled."
        }
        for ($k = 0; $k -lt 20; $k++) {
            if ($SubPopup.Elements[$targetIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 50
        }
        Assert-MenuItemFocused -TargetEl $SubPopup.Elements[$targetIdx] -ExpectedName $SubPopup.Names[$targetIdx] -ProcessId $p4.Id -SessionLabel 'S4' -ActionLabel 'Enter'
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendKey(0x0D) # VK_RETURN
    }

    # 1) Open Chapters submenu by keyboard, verify all 3 chapters are listed, and select "2. Middle*"
    $chapSub = Open-ChaptersSubmenuByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4
    $chapListNames = @($chapSub.Names | Where-Object { $_ -match '^\d+\.\s+' })
    if ($chapListNames.Count -ne 3) {
        throw "[S4] Expected 3 chapters in Chapters submenu, found $($chapListNames.Count): $($chapSub.Names -join ', ')"
    }
    Invoke-SubmenuItemByKeyboard -SubPopup $chapSub -MatchPattern '2. Middle*'

    $midDeadline = [DateTime]::UtcNow.AddSeconds(10)
    $midOk = $false
    while ([DateTime]::UtcNow -lt $midDeadline) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        if ($t.Elapsed -ge 7 -and $t.Elapsed -lt 16) { $midOk = $true; break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $midOk) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        throw "[S4] Selecting '2. Middle' from Chapters menu did not seek to 7..15s (raw='$($t.Raw)')."
    }
    Write-UiaLog "[S4] Chapter list keyboard selection -> Middle OK"

    # 2) Exercise Next Chapter via Chapters submenu by keyboard (Middle -> Finale, >= 15s)
    $chapSubNext = Open-ChaptersSubmenuByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4
    Invoke-SubmenuItemByKeyboard -SubPopup $chapSubNext -MatchPattern 'Next Chapter'
    $finDeadline = [DateTime]::UtcNow.AddSeconds(10)
    $finOk = $false
    while ([DateTime]::UtcNow -lt $finDeadline) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        if ($t.Elapsed -ge 15) { $finOk = $true; break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $finOk) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        throw "[S4] Next Chapter via Chapters menu did not seek to >= 15s (raw='$($t.Raw)')."
    }
    Write-UiaLog "[S4] Next Chapter keyboard selection -> Finale OK"

    # 3) Exercise Previous Chapter via Chapters submenu by keyboard (Finale -> Middle, 6..14s)
    $chapSubPrev = Open-ChaptersSubmenuByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4
    Invoke-SubmenuItemByKeyboard -SubPopup $chapSubPrev -MatchPattern 'Previous Chapter'
    $prevDeadline = [DateTime]::UtcNow.AddSeconds(10)
    $prevOk = $false
    while ([DateTime]::UtcNow -lt $prevDeadline) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        if ($t.Elapsed -ge 6 -and $t.Elapsed -lt 15) { $prevOk = $true; break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $prevOk) {
        $t = Get-ElapsedSecondsFromUi -MainEl $main4
        throw "[S4] Previous Chapter via Chapters menu did not seek back to 6..14s (raw='$($t.Raw)')."
    }
    Write-UiaLog "[S4] Previous Chapter keyboard selection -> Middle OK"

    # 4) Exercise 1.7.0 Subtitles submenu (with media loaded) and playback shortcuts by keyboard (G/H, Shift+A/Shift+B, E).
    $stopBtn4 = $main4.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
    if (-not $stopBtn4) { throw "[S4] Could not find 'Stop' button before sending 1.7.0 shortcuts." }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4 -SubmenuName 'Subtitles' -ExpectedChildNames @('Load Subtitle File...', 'Auto-Load Sidecar Subtitles') -SessionLabel 'S4'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100

    [UiaWin32Helper]::SendKey(0x47) # G -> Subtitle delay -50 ms
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Sub -50 ms' -Context 'G key')
    [UiaWin32Helper]::SendKey(0x48) # H -> Subtitle delay 0 ms
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Subtitle delay: 0 ms' -Context 'H key to 0 ms')
    [UiaWin32Helper]::SendKey(0x48) # H -> Subtitle delay +50 ms
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Sub +50 ms' -Context 'H key to +50 ms')
    [UiaWin32Helper]::SendShiftKey(0x44) # Shift+D -> Reset delays
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Subtitle and audio delays reset' -Context 'Shift+D reset delays')
    Write-UiaLog "[S4] Delay keyboard shortcuts (G/H/Shift+D) verified via status bar"

    $elBeforeAb = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
    [UiaWin32Helper]::SendShiftKey(0x41) # Shift+A -> Mark A
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'A 00:' -Context 'Shift+A mark A')
    $abWaitDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $abWaitDl) {
        if ((Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed -ge ($elBeforeAb + 2)) { break }
        Start-Sleep -Milliseconds 150
    }
    [UiaWin32Helper]::SendShiftKey(0x42) # Shift+B -> Mark B
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'A-B 00:' -Context 'Shift+B mark B')
    [UiaWin32Helper]::SendShiftKey(0x43) # Shift+C -> Clear A-B
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'A-B repeat cleared' -Context 'Shift+C clear A-B')
    Write-UiaLog "[S4] A-B repeat keyboard shortcuts (Shift+A/Shift+B/Shift+C) verified via status bar"

    [UiaWin32Helper]::SendKey(0x45) # E -> pause and step forward one frame
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Stepped forward one frame' -Context 'E frame step')
    Start-Sleep -Milliseconds 250
    $elBeforeStep = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
    if ($elBeforeStep -lt 0) { throw "[S4] Could not read elapsed time before repeated E frame steps." }
    for ($s = 0; $s -lt 6; $s++) {
        [UiaWin32Helper]::SendKey(0x45) # +200 ms per frame at 5 fps -> +1200 ms total
        Start-Sleep -Milliseconds 120
    }
    $stepDl = [DateTime]::UtcNow.AddSeconds(4)
    $elAfterStep = $elBeforeStep
    while ([DateTime]::UtcNow -lt $stepDl) {
        $elAfterStep = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
        if ($elAfterStep -ge ($elBeforeStep + 1)) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($elAfterStep -lt ($elBeforeStep + 1)) {
        throw "[S4] Expected elapsed time label to advance by >= 1s after 6 E frame steps at 5 fps (before=$elBeforeStep, after=$elAfterStep)."
    }
    Write-UiaLog "[S4] Frame step keyboard shortcut (E) verified via status bar and elapsed time ($elBeforeStep -> $elAfterStep s)"

    # 5) Exercise 1.8.0 Deinterlace (D shortcut + menu) and Bookmarks (Ctrl+D add + Enter, Bookmarks submenu, Ctrl+Shift+B dialog + Esc).
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x44) # D -> Auto
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Deinterlace: Auto' -Context 'D deinterlace Auto')
    [UiaWin32Helper]::SendKey(0x44) # D -> Blend
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Deinterlace: Blend' -Context 'D deinterlace Blend')
    Write-UiaLog "[S4] Deinterlace keyboard shortcut (D) verified via status bar"

    # Helper to add a named bookmark via Ctrl+D -> set name -> Enter and return elapsed seconds before opening dialog.
    function Add-BookmarkByKeyboard {
        param(
            [string]$Label,
            [string]$BookmarkName
        )
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
        $stopBtn4.SetFocus()
        Start-Sleep -Milliseconds 100
        $sec = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
        if ($sec -lt 0) { throw "[S4] Could not read elapsed time before adding bookmark '$Label'." }
        [UiaWin32Helper]::SendCtrlKey(0x44) # Ctrl+D -> Add Bookmark dialog
        $addWin = $null
        $addDl = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $addDl) {
            $addWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4.Id) |
                Where-Object { $_.Hwnd -ne $hwnd4 -and $_.Title -eq 'Add Bookmark' } |
                Select-Object -First 1
            if ($addWin) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $addWin) {
            throw "[S4] Ctrl+D did not open 'Add Bookmark' dialog within 8s ($Label)."
        }
        Start-Sleep -Milliseconds 120
        $addEl = [System.Windows.Automation.AutomationElement]::FromHandle($addWin.Hwnd)
        $nameBoxCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmark name'))
        )
        $nameBox = $addEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nameBoxCond)
        if (-not $nameBox) {
            throw "[S4] Could not find 'Bookmark name' Edit box inside 'Add Bookmark' dialog ($Label)."
        }
        $valPat = $nameBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $valPat.SetValue($BookmarkName)
        Start-Sleep -Milliseconds 80
        [void][UiaWin32Helper]::SetForegroundWindow($addWin.Hwnd)
        [UiaWin32Helper]::SendKey(0x0D) # Enter -> save bookmark
        [void](Wait-StatusBarContains -MainEl $main4 -Substring "Added bookmark: $BookmarkName" -Context "Ctrl+D save bookmark $Label")
        Start-Sleep -Milliseconds 200
        return $sec
    }

    function Wait-SeekHelpTextContains {
        param(
            [System.Windows.Automation.AutomationElement]$MainEl,
            [string]$ExpectedName,
            [string]$ExcludedName,
            [string]$Context
        )
        $seekCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Slider)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek'))
        )
        $seekEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond)
        if (-not $seekEl) {
            throw "[S4] Could not find UIA 'Seek' Slider control ($Context)."
        }
        $helpDl = [DateTime]::UtcNow.AddSeconds(4)
        $lastHelp = ''
        while ([DateTime]::UtcNow -lt $helpDl) {
            $lastHelp = [string]$seekEl.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::HelpTextProperty)
            if ($lastHelp.Contains($ExpectedName) -and -not $lastHelp.Contains($ExcludedName)) {
                return $lastHelp
            }
            Start-Sleep -Milliseconds 120
        }
        throw "[S4] Seek slider UIA HelpText did not expose '$ExpectedName' (without '$ExcludedName') after $Context (got '$lastHelp')."
    }

    # Jump to Chapter 1 (~0s) for bm1, then Chapter 2 (~8s) for bm2 so both bookmarks are
    # separated by ~8s and never depend on arrow keys (which WinForms consumes on focused buttons).
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x50) # Ctrl+Shift+P -> Chapter 1 (~0s)
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Chapter ' -Context 'Ctrl+Shift+P before bm1')
    $c1Dl = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $c1Dl) {
        if ((Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed -le 3) { break }
        Start-Sleep -Milliseconds 150
    }
    $bm1Name = 'Intro Mark'
    $bm2Name = 'Middle Mark'
    $bm1Sec = Add-BookmarkByKeyboard -Label 'first' -BookmarkName $bm1Name

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x4E) # Ctrl+Shift+N -> Next Chapter
    [void](Wait-StatusBarContains -MainEl $main4 -Substring 'Chapter ' -Context 'Ctrl+Shift+N before bm2')
    $seekDl = [DateTime]::UtcNow.AddSeconds(6)
    $bm2Ready = $bm1Sec
    while ([DateTime]::UtcNow -lt $seekDl) {
        $bm2Ready = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
        if ($bm2Ready -ge ($bm1Sec + 4)) { break }
        Start-Sleep -Milliseconds 150
    }
    if ($bm2Ready -lt ($bm1Sec + 4)) {
        throw "[S4] Expected Chapter 2 jump to advance at least 4s before second bookmark (bm1=$bm1Sec, now=$bm2Ready)."
    }
    $bm2Sec = Add-BookmarkByKeyboard -Label 'second' -BookmarkName $bm2Name

    Test-PlaybackSubmenuByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4 -SubmenuName 'Bookmarks' -ExpectedChildNames @('Add Bookmark...', 'Manage Bookmarks...', 'Next Bookmark', 'Previous Bookmark', 'Export Bookmarks as Chapters...', 'Show Seek Bar Bookmark Ticks') -SessionLabel 'S4'

    function Wait-BookmarkNotification {
        param(
            [UiaNotificationListener]$Listener,
            [string]$ExpectedName,
            [string]$ExcludedName,
            [string]$Context
        )
        $received = New-Object System.Collections.Generic.List[string]
        $notifDl = [DateTime]::UtcNow.AddSeconds(4)
        while ([DateTime]::UtcNow -lt $notifDl) {
            foreach ($msg in $Listener.DrainMessages()) {
                $received.Add($msg)
                if ($msg.Contains($ExpectedName) -and -not $msg.Contains($ExcludedName)) {
                    return $msg
                }
            }
            Start-Sleep -Milliseconds 100
        }
        $summary = if ($received.Count -eq 0) { '0 notifications' } else { ($received | ForEach-Object { "'$_'" }) -join ', ' }
        throw "[S4] Did not receive UIA notification containing '$ExpectedName' (without '$ExcludedName') after $Context (received: $summary)."
    }

    # Exercise Shift+F2 (Previous Bookmark) and F2 (Next Bookmark) by keyboard, checking elapsed time label,
    # reading the jumped bookmark's name from the Seek slider's UIA HelpText property, AND listening for the
    # real UIA Notification event emitted via RaiseAutomationNotification.
    $bmNotifListener = New-Object UiaNotificationListener ($hwnd4)
    try {
        Start-Sleep -Milliseconds 100
        $bmNotifListener.Clear()
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
        $stopBtn4.SetFocus()
        Start-Sleep -Milliseconds 100
        [UiaWin32Helper]::SendShiftKey(0x71) # Shift+F2 -> Previous Bookmark
        [void](Wait-StatusBarContains -MainEl $main4 -Substring "Jumped to bookmark: $bm1Name" -Context 'Shift+F2 previous bookmark')
        $prevDl = [DateTime]::UtcNow.AddSeconds(6)
        $afterPrev = -1
        while ([DateTime]::UtcNow -lt $prevDl) {
            $afterPrev = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
            if ($afterPrev -ge 0 -and [Math]::Abs($afterPrev - $bm1Sec) -le 2 -and $afterPrev -lt ($bm2Sec - 1)) { break }
            Start-Sleep -Milliseconds 150
        }
        if ($afterPrev -lt 0 -or [Math]::Abs($afterPrev - $bm1Sec) -gt 2 -or $afterPrev -ge ($bm2Sec - 1)) {
            throw "[S4] Shift+F2 did not jump elapsed time label near first bookmark (expected ~${bm1Sec}s, bm2=${bm2Sec}s, got ${afterPrev}s)."
        }
        $seekHelpPrev = Wait-SeekHelpTextContains -MainEl $main4 -ExpectedName $bm1Name -ExcludedName $bm2Name -Context 'Shift+F2'
        $notifPrev = Wait-BookmarkNotification -Listener $bmNotifListener -ExpectedName $bm1Name -ExcludedName $bm2Name -Context 'Shift+F2'

        $bmNotifListener.Clear()
        [UiaWin32Helper]::SendKey(0x71) # F2 -> Next Bookmark
        [void](Wait-StatusBarContains -MainEl $main4 -Substring "Jumped to bookmark: $bm2Name" -Context 'F2 next bookmark')
        $nextDl = [DateTime]::UtcNow.AddSeconds(6)
        $afterNext = -1
        while ([DateTime]::UtcNow -lt $nextDl) {
            $afterNext = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
            if ($afterNext -ge 0 -and [Math]::Abs($afterNext - $bm2Sec) -le 2 -and $afterNext -gt ($bm1Sec + 1)) { break }
            Start-Sleep -Milliseconds 150
        }
        if ($afterNext -lt 0 -or [Math]::Abs($afterNext - $bm2Sec) -gt 2 -or $afterNext -le ($bm1Sec + 1)) {
            throw "[S4] F2 did not jump elapsed time label near second bookmark (expected ~${bm2Sec}s, bm1=${bm1Sec}s, got ${afterNext}s)."
        }
        $seekHelpNext = Wait-SeekHelpTextContains -MainEl $main4 -ExpectedName $bm2Name -ExcludedName $bm1Name -Context 'F2'
        $notifNext = Wait-BookmarkNotification -Listener $bmNotifListener -ExpectedName $bm2Name -ExcludedName $bm1Name -Context 'F2'
        Write-UiaLog "[S4] Bookmark navigation shortcuts (Shift+F2 -> ${afterPrev}s, F2 -> ${afterNext}s; marks ${bm1Sec}s / ${bm2Sec}s) verified via keyboard and elapsed time label"
        Write-UiaLog "[S4] Seek slider UIA HelpText verified after Shift+F2 ('$seekHelpPrev') and F2 ('$seekHelpNext')"
        Write-UiaLog "[S4] Bookmark UIA notifications verified after Shift+F2 ('$notifPrev') and F2 ('$notifNext')"
    }
    finally {
        $bmNotifListener.Dispose()
    }

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B -> Manage Bookmarks dialog
    $mgrBmWin = $null
    $mgrBmDl = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $mgrBmDl) {
        $mgrBmWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4 -and $_.Title -eq 'Manage Bookmarks' } |
            Select-Object -First 1
        if ($mgrBmWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mgrBmWin) {
        throw "[S4] Ctrl+Shift+B did not open 'Manage Bookmarks' dialog within 8s."
    }
    Start-Sleep -Milliseconds 120
    $mgrBmEl = [System.Windows.Automation.AutomationElement]::FromHandle($mgrBmWin.Hwnd)
    $bmListCond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmarks list')))
    $bmListEl = $null
    $bmListItems = @()
    $bmListDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $bmListDl) {
        $bmListEl = $mgrBmEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bmListCond)
        if ($bmListEl) {
            $rawChildren = $bmListEl.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
            $nonScroll = @()
            for ($ci = 0; $ci -lt $rawChildren.Count; $ci++) {
                $ch = $rawChildren.Item($ci)
                if ($ch.Current.ControlType -ne [System.Windows.Automation.ControlType]::ScrollBar) {
                    $nonScroll += $ch
                }
            }
            if ($nonScroll.Count -ge 2) {
                $bmListItems = $nonScroll
                break
            }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $bmListEl) {
        throw "[S4] Manage Bookmarks dialog did not expose 'Bookmarks list' UIA List within 5s."
    }
    if ($bmListItems.Count -ne 2) {
        throw "[S4] Expected exactly 2 UIA elements inside 'Bookmarks list' (excluding ScrollBar), got $($bmListItems.Count)."
    }
    $bmParsedTimes = @()
    for ($bi = 0; $bi -lt $bmListItems.Count; $bi++) {
        $itemEl = $bmListItems[$bi]
        if ($itemEl.Current.ControlType -ne [System.Windows.Automation.ControlType]::ListItem) {
            throw "[S4] Bookmark element $bi in 'Bookmarks list' has ControlType $($itemEl.Current.ControlType.ProgrammaticName) (expected ListItem)."
        }
        $grandChildren = $itemEl.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
        if ($grandChildren.Count -ne 0) {
            throw "[S4] Bookmark ListItem $bi expected 0 UIA children (one element per bookmark), got $($grandChildren.Count)."
        }
        $itemName = [string]$itemEl.Current.Name
        if ($itemName -notmatch '^(\d{2}:\d{2}(?::\d{2})?)\s+-\s+(.+)$') {
            throw "[S4] Bookmark ListItem $bi Name '$itemName' does not match '<time> - <label>' format."
        }
        $tStr = $Matches[1]
        $tParts = $tStr -split ':'
        $tSec = if ($tParts.Count -eq 3) { ([int]$tParts[0] * 3600) + ([int]$tParts[1] * 60) + [int]$tParts[2] } else { ([int]$tParts[0] * 60) + [int]$tParts[1] }
        $bmParsedTimes += $tSec
    }
    $bm0Name = [string]$bmListItems[0].Current.Name
    $bm1ItemName = [string]$bmListItems[1].Current.Name
    if (-not $bm0Name.Contains($bm1Name) -or -not $bm1ItemName.Contains($bm2Name)) {
        throw "[S4] Manage Bookmarks UIA list items did not match expected names in order: [0]='$bm0Name' (expect '$bm1Name'), [1]='$bm1ItemName' (expect '$bm2Name')."
    }
    if ($bmParsedTimes[0] -gt $bmParsedTimes[1]) {
        throw "[S4] Manage Bookmarks UIA list items are not in ascending time order: $($bmParsedTimes[0])s > $($bmParsedTimes[1])s."
    }
    Write-UiaLog "[S4] Manage Bookmarks UIA list verified (2 ListItems, 0 children each, time order): [0]='$bm0Name', [1]='$bm1ItemName'"
    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWin.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc -> close Manage Bookmarks
    Start-Sleep -Milliseconds 200
    Write-UiaLog "[S4] Bookmarks keyboard flow (Ctrl+D x2, Bookmarks menu, Shift+F2/F2, Ctrl+Shift+B) verified"

    # Verify visible seek-bar bookmark ticks without hovering, toggle setting OFF via keyboard,
    # confirm ticks disappear and setting persists across restart, then toggle back ON and confirm
    # ticks reappear with >= 80% of expected tick pixels at >= 3.0:1 WCAG 2.2 contrast and
    # median contrast across every changed pixel >= 3.0:1.
    $tickContrastHelper = Join-Path $PSScriptRoot 'Measure-SeekBarTickContrast.ps1'
    if (-not (Test-Path -LiteralPath $tickContrastHelper)) {
        throw "[S4] Missing tick contrast helper script: $tickContrastHelper"
    }
    . $tickContrastHelper

    function Capture-SeekBarBitmap {
        param([System.Windows.Automation.AutomationElement]$MainEl, [IntPtr]$Hwnd, [string]$Context)
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [void][UiaWin32Helper]::SetCursorPos(5, 5)
        Start-Sleep -Milliseconds 350
        $seekCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
        $seekEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond)
        if (-not $seekEl) { throw "[S4] Could not find Seek slider for bitmap capture ($Context)." }
        $rect = $seekEl.Current.BoundingRectangle
        $x = [int][Math]::Floor($rect.X)
        $y = [int][Math]::Floor($rect.Y)
        $w = [int][Math]::Ceiling($rect.Width)
        $h = [int][Math]::Ceiling($rect.Height)
        if ($w -le 20 -or $h -le 10) { throw "[S4] Invalid Seek slider bounds ($x,$y,${w}x${h}) for $Context." }
        $bmp = New-Object System.Drawing.Bitmap ($w, $h)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size ($w, $h)))
        }
        finally {
            $g.Dispose()
        }
        return $bmp
    }

    function Toggle-ShowBookmarkTicksByKeyboard {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [bool]$ExpectedChecked, [string]$Context)
        $focusTarget = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
        if ($focusTarget) {
            [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
            try { $focusTarget.SetFocus() } catch { }
            Start-Sleep -Milliseconds 60
        }
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> Playback menu
        $pbPopup = $null
        $dl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $dl) {
            $pbPopup = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null | Where-Object { $_.Names -contains 'Bookmarks' } | Select-Object -First 1
            if ($pbPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $pbPopup) { throw "[S4] Alt+P did not open Playback menu for $Context." }
        $bmIdx = -1
        for ($i = 0; $i -lt $pbPopup.Names.Count; $i++) { if ($pbPopup.Names[$i] -eq 'Bookmarks') { $bmIdx = $i; break } }
        for ($k = 0; $k -lt 30; $k++) {
            if ($pbPopup.Elements[$bmIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28)
            Start-Sleep -Milliseconds 45
        }
        Assert-MenuItemFocused -TargetEl $pbPopup.Elements[$bmIdx] -ExpectedName 'Bookmarks' -ProcessId $PidVal -SessionLabel 'S4' -ActionLabel 'Right arrow'
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT
        $exclude = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$exclude.Add($pbPopup.Hwnd)
        $subPopup = $null
        $subDl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $subDl) {
            $subPopup = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $exclude | Where-Object { $_.Names -contains 'Show Seek Bar Bookmark Ticks' } | Select-Object -First 1
            if ($subPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $subPopup) { throw "[S4] Bookmarks submenu missing 'Show Seek Bar Bookmark Ticks' ($Context)." }
        $tickIdx = -1
        for ($i = 0; $i -lt $subPopup.Names.Count; $i++) { if ($subPopup.Names[$i] -eq 'Show Seek Bar Bookmark Ticks') { $tickIdx = $i; break } }
        for ($k = 0; $k -lt 20; $k++) {
            if ($subPopup.Elements[$tickIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28)
            Start-Sleep -Milliseconds 45
        }
        $tickEl = $subPopup.Elements[$tickIdx]
        Assert-MenuItemFocused -TargetEl $tickEl -ExpectedName 'Show Seek Bar Bookmark Ticks' -ProcessId $PidVal -SessionLabel 'S4' -ActionLabel 'Enter'
        $tpObj = $null
        if (-not $tickEl.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tpObj)) {
            $pats = ($tickEl.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ', '
            throw "[S4] 'Show Seek Bar Bookmark Ticks' does not expose TogglePattern ($Context; supported: $pats)."
        }
        $actualChecked = ($tpObj.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On)
        if ($actualChecked -ne $ExpectedChecked) {
            throw "[S4] Expected 'Show Seek Bar Bookmark Ticks' ToggleState=$ExpectedChecked ($Context), got $($tpObj.Current.ToggleState)."
        }
        [UiaWin32Helper]::SendKey(0x0D) # Enter -> toggle setting and close menu
        Start-Sleep -Milliseconds 250
        Write-UiaLog "[S4] Toggled 'Show Seek Bar Bookmark Ticks' from $actualChecked to $(-not $actualChecked) via keyboard ($Context)"
    }

    function Get-SeekBarRangeValue {
        param([System.Windows.Automation.AutomationElement]$MainEl)
        $seekCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
        $seekEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond)
        if (-not $seekEl) { throw "[S4] Could not find 'Seek' slider to read ValuePattern." }
        $vpObj = $null
        if (-not $seekEl.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vpObj)) {
            $pats = ($seekEl.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ','
            throw "[S4] Seek Slider does not expose ValuePattern (supported: $pats)."
        }
        $rawVal = [string]([System.Windows.Automation.ValuePattern]$vpObj).Current.Value
        $parsed = 0.0
        if (-not [double]::TryParse($rawVal, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -or
            [double]::IsNaN($parsed) -or [double]::IsInfinity($parsed)) {
            throw "[S4] Seek Slider ValuePattern returned empty or non-numeric value '$rawVal'."
        }
        return $parsed
    }

    function Get-ExpectedBookmarkTickGeometry {
        param(
            [System.Windows.Automation.AutomationElement]$MainEl,
            [string]$ProfileDir,
            [int]$ExpectedCount = 2
        )
        $seekCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
        $seekEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond)
        if (-not $seekEl) { throw "[S4] Could not find Seek slider for expected tick geometry." }
        $rect = $seekEl.Current.BoundingRectangle
        $w = [int][Math]::Ceiling($rect.Width)
        $h = [int][Math]::Ceiling($rect.Height)

        $dbPath = Join-Path $ProfileDir 'playlist.db'
        $pyOut = (& python -c "import sqlite3, sys; c = sqlite3.connect(sys.argv[1]); dur = c.execute('SELECT DurationMs FROM MediaFiles WHERE DurationMs > 0 LIMIT 1').fetchone(); bms = [str(r[0]) for r in c.execute('SELECT PositionMs FROM Bookmarks ORDER BY PositionMs ASC').fetchall()]; c.close(); print((str(dur[0]) if dur else '0') + '|' + ','.join(bms))" $dbPath).Trim()
        if ($LASTEXITCODE -ne 0 -or $pyOut -notmatch '^(\d+)\|(.*)$') {
            throw "[S4] Could not read bookmark positions and duration from $dbPath (out='$pyOut', exit=$LASTEXITCODE)."
        }
        $durMs = [double]$Matches[1]
        $bmList = @($Matches[2] -split ',' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { [double]$_ })
        if ($durMs -le 0 -or $bmList.Count -ne $ExpectedCount) {
            throw "[S4] Expected duration > 0 and $ExpectedCount bookmark(s) in $dbPath, got durMs=$durMs count=$($bmList.Count)."
        }

        [int]$trackLeft = 0; [int]$trackWidth = 0
        [int]$aboveTop = 0; [int]$aboveBottom = 0
        [int]$belowTop = 0; [int]$belowBottom = 0
        # Use an in-process TrackBar matching SeekTrackBar's properties; never send TBM_GETCHANNELRECT/TBM_GETTHUMBRECT cross-process.
        $probeTb = New-Object System.Windows.Forms.TrackBar
        try {
            $probeTb.AutoSize = $false
            $probeTb.Minimum = 0
            $probeTb.Maximum = 1000
            $probeTb.TickStyle = [System.Windows.Forms.TickStyle]::None
            $probeTb.Size = New-Object System.Drawing.Size ($w, $h)
            $probeTb.CreateControl()
            [UiaWin32Helper]::GetTrackBarTickGeometry($probeTb.Handle, $w, $h, [ref]$trackLeft, [ref]$trackWidth, [ref]$aboveTop, [ref]$aboveBottom, [ref]$belowTop, [ref]$belowBottom)
        }
        finally {
            $probeTb.Dispose()
        }

        $thumbDiag = 'n/a'
        try {
            $thumbCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Thumb)
            $thumbEl = $seekEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $thumbCond)
            if ($thumbEl) {
                $tr = $thumbEl.Current.BoundingRectangle
                $thumbDiag = ("w={0:F0} top={1:F0} bot={2:F0}" -f $tr.Width, ($tr.Top - $rect.Top), ($tr.Bottom - $rect.Top))
            }
        }
        catch { }
        Write-UiaLog "[S4] In-process TrackBar geometry: size=${w}x${h} trackLeft=$trackLeft trackWidth=$trackWidth above=$aboveTop-$aboveBottom below=$belowTop-$belowBottom liveThumb=($thumbDiag)"

        $centers = New-Object System.Collections.Generic.List[string]
        foreach ($posMs in $bmList) {
            $frac = [Math]::Max(0.0, [Math]::Min(1.0, $posMs / $durMs))
            $cx = $trackLeft + [int][Math]::Round($frac * $trackWidth)
            $centers.Add([string]$cx)
        }
        $yRanges = New-Object System.Collections.Generic.List[string]
        if ($aboveBottom -ge $aboveTop) {
            $yRanges.Add("$([Math]::Max(0, $aboveTop - 1))-$([Math]::Min($h - 1, $aboveBottom + 1))")
        }
        if ($belowBottom -ge $belowTop) {
            $yRanges.Add("$([Math]::Max(0, $belowTop - 1))-$([Math]::Min($h - 1, $belowBottom + 1))")
        }
        return [pscustomobject]@{
            CentersPx = ($centers.ToArray() -join ',')
            YRanges   = ($yRanges.ToArray() -join ',')
        }
    }

    function Ensure-SessionPaused {
        param([System.Windows.Automation.AutomationElement]$MainEl, [IntPtr]$Hwnd, [string]$Context)
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            $t0 = (Get-ElapsedSecondsFromUi -MainEl $MainEl).Elapsed
            $rv0 = Get-SeekBarRangeValue -MainEl $MainEl
            Start-Sleep -Milliseconds 600
            $t1 = (Get-ElapsedSecondsFromUi -MainEl $MainEl).Elapsed
            $rv1 = Get-SeekBarRangeValue -MainEl $MainEl
            $rvStable = ($null -ne $rv0 -and $null -ne $rv1 -and $rv0 -eq $rv1)
            if ($t1 -eq $t0 -and $rvStable) {
                return
            }
            $stopEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
            if ($stopEl) {
                [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
                try { $stopEl.SetFocus() } catch { }
                Start-Sleep -Milliseconds 60
            }
            [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
            [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
            Start-Sleep -Milliseconds 350
        }
        $tFinal0 = (Get-ElapsedSecondsFromUi -MainEl $MainEl).Elapsed
        $rvFinal0 = Get-SeekBarRangeValue -MainEl $MainEl
        Start-Sleep -Milliseconds 600
        $tFinal1 = (Get-ElapsedSecondsFromUi -MainEl $MainEl).Elapsed
        $rvFinal1 = Get-SeekBarRangeValue -MainEl $MainEl
        $rvFinalStable = ($null -ne $rvFinal0 -and $null -ne $rvFinal1 -and $rvFinal0 -eq $rvFinal1)
        if ($tFinal1 -ne $tFinal0 -or -not $rvFinalStable) {
            throw "[S4] Could not stabilize paused playback for $Context (elapsed ${tFinal0}s -> ${tFinal1}s, seekRange $rvFinal0 -> $rvFinal1)."
        }
    }

    # 5b) Exercise Ctrl+G Go to Time: F1 lists Ctrl+G, past-end is refused, and 3 jumps match FFmpeg-decoded frames.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4)
    $stopBtn4.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x70) # F1 -> Keyboard Shortcuts
    $f1Win = $null
    $f1Dl = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $f1Dl) {
        $f1Win = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4 -and $_.Title -eq 'Keyboard Shortcuts' } |
            Select-Object -First 1
        if ($f1Win) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $f1Win) { throw "[S4] F1 did not open 'Keyboard Shortcuts' dialog within 6s." }
    $f1El = [System.Windows.Automation.AutomationElement]::FromHandle($f1Win.Hwnd)
    $f1RowCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)
    $f1ListCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $f1HasCtrlG = $false
    foreach ($f1Item in $f1El.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.OrCondition($f1RowCond, $f1ListCond)))) {
        $rowText = [string]$f1Item.Current.Name
        if ($rowText.IndexOf('Ctrl+G', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $f1HasCtrlG = $true
            break
        }
        $tCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
        foreach ($cell in $f1Item.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tCond)) {
            if (([string]$cell.Current.Name).IndexOf('Ctrl+G', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                $f1HasCtrlG = $true
                break
            }
        }
        if ($f1HasCtrlG) { break }
    }
    [void][UiaWin32Helper]::SetForegroundWindow($f1Win.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    Start-Sleep -Milliseconds 150
    if (-not $f1HasCtrlG) { throw "[S4] F1 Keyboard Shortcuts dialog did not list 'Ctrl+G'." }
    Write-UiaLog "[S4] F1 Keyboard Shortcuts dialog lists Ctrl+G"

    Ensure-SessionPaused -MainEl $main4 -Hwnd $hwnd4 -Context 'before Ctrl+G frame check'

    # Locate the video viewport (Control_Video = 'Video', fallback to Panel_VideoContainer = 'Video container').
    $videoEl4 = $main4.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Video')))
    if (-not $videoEl4) {
        $videoEl4 = $main4.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Video container')))
    }
    if (-not $videoEl4) { throw "[S4] Could not locate video viewport element for Ctrl+G FFmpeg frame verification." }

    function Get-FrameMaeTo160x120 {
        param([System.Drawing.Bitmap]$Captured160, [System.Drawing.Bitmap]$Reference160)
        $sum = 0.0
        $count = 0
        for ($y = 6; $y -lt 114; $y += 3) {
            for ($x = 6; $x -lt 154; $x += 3) {
                $c1 = $Captured160.GetPixel($x, $y)
                $c2 = $Reference160.GetPixel($x, $y)
                $sum += [Math]::Abs([int]$c1.R - [int]$c2.R) + [Math]::Abs([int]$c1.G - [int]$c2.G) + [Math]::Abs([int]$c1.B - [int]$c2.B)
                $count += 3
            }
        }
        return ($sum / $count)
    }

    function Capture-VideoFrame160x120 {
        param([System.Windows.Automation.AutomationElement]$VideoEl, [IntPtr]$Hwnd)
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [void][UiaWin32Helper]::SetCursorPos(5, 5)
        Start-Sleep -Milliseconds 60
        $vr = $VideoEl.Current.BoundingRectangle
        $vx = [int][Math]::Round($vr.Left)
        $vy = [int][Math]::Round($vr.Top)
        $vw = [int][Math]::Round($vr.Width)
        $vh = [int][Math]::Round($vr.Height)
        if ($vw -lt 80 -or $vh -lt 60) {
            throw "[S4] Video viewport bounds invalid for frame capture: ${vw}x${vh} at ($vx,$vy)."
        }
        # Fit 4:3 frame (160x120) centered inside viewport.
        $fitW = $vw
        $fitH = [int][Math]::Round($vw * 3.0 / 4.0)
        if ($fitH -gt $vh) {
            $fitH = $vh
            $fitW = [int][Math]::Round($vh * 4.0 / 3.0)
        }
        $cx = $vx + [int][Math]::Floor(($vw - $fitW) / 2.0)
        $cy = $vy + [int][Math]::Floor(($vh - $fitH) / 2.0)
        $fullBmp = New-Object System.Drawing.Bitmap ($fitW, $fitH)
        $smallBmp = New-Object System.Drawing.Bitmap (160, 120)
        try {
            $gFull = [System.Drawing.Graphics]::FromImage($fullBmp)
            try { $gFull.CopyFromScreen($cx, $cy, 0, 0, (New-Object System.Drawing.Size ($fitW, $fitH))) } finally { $gFull.Dispose() }
            $gSmall = [System.Drawing.Graphics]::FromImage($smallBmp)
            try {
                $gSmall.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::Bilinear
                $gSmall.DrawImage($fullBmp, 0, 0, 160, 120)
            }
            finally { $gSmall.Dispose() }
            return $smallBmp
        }
        catch {
            $smallBmp.Dispose()
            throw
        }
        finally {
            $fullBmp.Dispose()
        }
    }

    function Open-GoToTimeDialog {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$FocusEl)
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        $FocusEl.SetFocus()
        Start-Sleep -Milliseconds 100
        [UiaWin32Helper]::SendCtrlKey(0x47) # Ctrl+G
        $dl = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $dl) {
            $win = [UiaWin32Helper]::GetVisibleWindowsForProcess($PidVal) |
                Where-Object { $_.Hwnd -ne $Hwnd -and $_.Title -eq 'Go to Time' } |
                Select-Object -First 1
            if ($win) { return $win }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4] Ctrl+G did not open 'Go to Time' dialog within 8s."
    }

    $gotoTargets = @(
        @{ Sec = 4;  Label = '00:04' },
        @{ Sec = 20; Label = '00:20' },
        @{ Sec = 12; Label = '00:12' }
    )
    $gotoRefBmps = @{}
    try {
        foreach ($gt in $gotoTargets) {
            $refPath = Join-Path $workRoot ("goto_ref_{0:D2}.png" -f $gt.Sec)
            & $ffmpegCmd.Source -y -hide_banner -loglevel error -ss $gt.Sec -i $chapterVideo -frames:v 1 $refPath
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $refPath)) {
                throw "[S4] ffmpeg failed to extract reference frame at $($gt.Label) -> $refPath."
            }
            $gotoRefBmps[$gt.Sec] = New-Object System.Drawing.Bitmap ($refPath)
        }

        $gotoBoxCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Target time'))
        )
        $gotoErrCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Validation message'))
        )

        # Jump 1 checks past-end refusal first before entering 00:04.
        $pastEndChecked = $false
        $gotoSummary = New-Object System.Collections.Generic.List[string]
        foreach ($gt in $gotoTargets) {
            $gotoWin = Open-GoToTimeDialog -Hwnd $hwnd4 -PidVal $p4.Id -FocusEl $stopBtn4
            $gotoEl = [System.Windows.Automation.AutomationElement]::FromHandle($gotoWin.Hwnd)
            $gotoBox = $gotoEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $gotoBoxCond)
            if (-not $gotoBox) { throw "[S4] Could not find 'Target time' Edit box in 'Go to Time' dialog." }
            $gotoVal = $gotoBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)

            if (-not $pastEndChecked) {
                $gotoVal.SetValue('00:59')
                [void][UiaWin32Helper]::SetForegroundWindow($gotoWin.Hwnd)
                [UiaWin32Helper]::SendKey(0x0D) # Enter -> must refuse past-end
                $errDl = [DateTime]::UtcNow.AddSeconds(4)
                $errOk = $false
                $errText = ''
                while ([DateTime]::UtcNow -lt $errDl) {
                    $errNode = $gotoEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $gotoErrCond)
                    if ($errNode) {
                        $errHwnd = [IntPtr]$errNode.Current.NativeWindowHandle
                        if ($errHwnd -ne [IntPtr]::Zero) { $errText = [UiaWin32Helper]::GetControlText($errHwnd).Trim() }
                        if ($errText.IndexOf('past the end', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { $errOk = $true; break }
                    }
                    Start-Sleep -Milliseconds 100
                }
                if (-not $errOk) { throw "[S4] 'Go to Time' dialog did not reject past-end time '00:59' (validation='$errText')." }
                $pastEndChecked = $true
            }

            $gotoVal.SetValue($gt.Label)
            [void][UiaWin32Helper]::SetForegroundWindow($gotoWin.Hwnd)
            [UiaWin32Helper]::SendKey(0x0D) # Enter -> jump
            [void](Wait-StatusBarContains -MainEl $main4 -Substring ("Jumped to " + $gt.Label) -Context ("Ctrl+G jump to " + $gt.Label))

            $frameDl = [DateTime]::UtcNow.AddSeconds(5)
            $matched = $false
            $lastMaes = @{}
            $lastElapsed = -1
            while ([DateTime]::UtcNow -lt $frameDl) {
                $lastElapsed = (Get-ElapsedSecondsFromUi -MainEl $main4).Elapsed
                $capBmp = Capture-VideoFrame160x120 -VideoEl $videoEl4 -Hwnd $hwnd4
                try {
                    foreach ($cand in $gotoTargets) {
                        $lastMaes[$cand.Sec] = Get-FrameMaeTo160x120 -Captured160 $capBmp -Reference160 $gotoRefBmps[$cand.Sec]
                    }
                }
                finally {
                    $capBmp.Dispose()
                }
                $targetMae = $lastMaes[$gt.Sec]
                $strictlyBest = $true
                foreach ($cand in $gotoTargets) {
                    if ($cand.Sec -ne $gt.Sec -and $lastMaes[$cand.Sec] -le $targetMae) {
                        $strictlyBest = $false
                    }
                }
                if ($strictlyBest -and $targetMae -lt 25.0 -and [Math]::Abs($lastElapsed - $gt.Sec) -le 1) {
                    $matched = $true
                    break
                }
                Start-Sleep -Milliseconds 200
            }
            $scoreStr = (($gotoTargets | ForEach-Object { "{0:D2}={1:F1}" -f $_.Sec, $lastMaes[$_.Sec] }) -join ' ')
            if (-not $matched) {
                throw "[S4] Ctrl+G jump to $($gt.Label) did not match FFmpeg frame (elapsed=${lastElapsed}s; MAE: $scoreStr)."
            }
            Write-UiaLog "[S4] Ctrl+G jump $($gt.Label) matched FFmpeg frame (elapsed=${lastElapsed}s; MAE: $scoreStr)"
            $gotoSummary.Add("$($gt.Label)=${lastElapsed}s[$($lastMaes[$gt.Sec].ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture))]")
        }
        Write-UiaLog "[S4] Go to Time keyboard flow verified (F1 Ctrl+G, past-end refused, 3 FFmpeg frames: $($gotoSummary -join ', '))"
    }
    finally {
        foreach ($bmpRef in $gotoRefBmps.Values) {
            if ($bmpRef) { $bmpRef.Dispose() }
        }
    }

    Ensure-SessionPaused -MainEl $main4 -Hwnd $hwnd4 -Context 'before tick capture'
    $tickGeomBefore = Get-ExpectedBookmarkTickGeometry -MainEl $main4 -ProfileDir $s4Profile -ExpectedCount 2
    Write-UiaLog "[S4] Expected tick geometry (before restart): centersX=[$($tickGeomBefore.CentersPx)] yRanges=[$($tickGeomBefore.YRanges)]"
    $bmpTicksOn = Capture-SeekBarBitmap -MainEl $main4 -Hwnd $hwnd4 -Context 'ticks ON before hide'
    try {
        Toggle-ShowBookmarkTicksByKeyboard -Hwnd $hwnd4 -PidVal $p4.Id -MainEl $main4 -ExpectedChecked $true -Context 'hide ticks'
        $bmpTicksOff = Capture-SeekBarBitmap -MainEl $main4 -Hwnd $hwnd4 -Context 'ticks OFF after hide'
        try {
            $tickContrastBefore = Measure-SeekBarTickContrast -OnBmp $bmpTicksOn -OffBmp $bmpTicksOff -Context 'ON vs OFF' -BookmarkCount 2 -ExpectedTickCentersPx $tickGeomBefore.CentersPx -ExpectedTickYRanges $tickGeomBefore.YRanges -MaxChangedFraction 1.10 -LogCallback { param($m) Write-UiaLog $m }
        }
        finally {
            $bmpTicksOff.Dispose()
        }
    }
    finally {
        $bmpTicksOn.Dispose()
    }

    Close-Cleanly -Proc $p4 -Hwnd $hwnd4
    $s4SettingsOff = Get-Content (Join-Path $s4Profile 'settings.json') -Raw | ConvertFrom-Json
    if ($s4SettingsOff.SettingsVersion -ne '11' -or $s4SettingsOff.ShowSeekBarBookmarkTicks -ne $false) {
        throw "[S4] Expected settings.json SettingsVersion='11' and ShowSeekBarBookmarkTicks=false after hide, got v=$($s4SettingsOff.SettingsVersion) show=$($s4SettingsOff.ShowSeekBarBookmarkTicks)."
    }

    # Relaunch with the same profile and chaptered clip to verify ShowSeekBarBookmarkTicks=false survives restart,
    # then toggle it back ON and verify visible bookmark ticks return at >= 3.0:1 contrast without hovering.
    Write-UiaLog "[S4] Relaunching chaptered clip to verify ShowSeekBarBookmarkTicks=false persistence"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4Profile, 'Process')
    $p4r = Start-Process -FilePath $resolvedExe -ArgumentList "`"$chapterVideo`"" -PassThru
    $spawnedProcs.Add($p4r)
    $hwnd4r = Wait-UntilReady -Proc $p4r -ProfileDir $s4Profile -TimeoutSeconds 60 -MinReadyCount 2
    $main4r = Get-MainAutomationElement -Hwnd $hwnd4r -ProcessId $p4r.Id
    $s4rBmDl = [DateTime]::UtcNow.AddSeconds(20)
    $s4rBmSeen = $false
    while ([DateTime]::UtcNow -lt $s4rBmDl) {
        $seekCondR = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
        $seekElR = $main4r.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCondR)
        if ($seekElR) {
            $helpR = [string]$seekElR.Current.HelpText
            if ($helpR.Contains($bm1Name) -or $helpR.Contains($bm2Name)) { $s4rBmSeen = $true; break }
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $s4rBmSeen) {
        throw "[S4] Relaunched chaptered clip did not load saved bookmarks into Seek slider HelpText within 20s."
    }
    Ensure-SessionPaused -MainEl $main4r -Hwnd $hwnd4r -Context 'after restart'
    $tickGeomAfter = Get-ExpectedBookmarkTickGeometry -MainEl $main4r -ProfileDir $s4Profile -ExpectedCount 2
    Write-UiaLog "[S4] Expected tick geometry (after restart): centersX=[$($tickGeomAfter.CentersPx)] yRanges=[$($tickGeomAfter.YRanges)]"
    $bmpRestartOff = Capture-SeekBarBitmap -MainEl $main4r -Hwnd $hwnd4r -Context 'ticks OFF after restart'
    try {
        Toggle-ShowBookmarkTicksByKeyboard -Hwnd $hwnd4r -PidVal $p4r.Id -MainEl $main4r -ExpectedChecked $false -Context 're-enable ticks after restart'
        $bmpRestartOn = Capture-SeekBarBitmap -MainEl $main4r -Hwnd $hwnd4r -Context 'ticks ON after restart'
        try {
            $tickContrastAfter = Measure-SeekBarTickContrast -OnBmp $bmpRestartOn -OffBmp $bmpRestartOff -Context 'restart OFF -> ON' -BookmarkCount 2 -ExpectedTickCentersPx $tickGeomAfter.CentersPx -ExpectedTickYRanges $tickGeomAfter.YRanges -MaxChangedFraction 1.10 -LogCallback { param($m) Write-UiaLog $m }
        }
        finally {
            $bmpRestartOn.Dispose()
        }
    }
    finally {
        $bmpRestartOff.Dispose()
    }

    # Verify UIA notification raised when a folder scan completes ("5 files added")
    $scanAnnounceDir = Join-Path $workRoot 's4-scan-announce'
    if (Test-Path -LiteralPath $scanAnnounceDir) { Remove-Item -LiteralPath $scanAnnounceDir -Recurse -Force }
    New-Item -ItemType Directory -Path $scanAnnounceDir | Out-Null
    for ($si = 1; $si -le 5; $si++) {
        Copy-Item -LiteralPath $chapterVideo -Destination (Join-Path $scanAnnounceDir ("clip_{0:D2}.mp4" -f $si)) -Force
    }
    $scanListener = New-Object UiaNotificationListener ($hwnd4r)
    try {
        Start-Sleep -Milliseconds 100
        $scanListener.Clear()
        [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4Profile, 'Process')
        $null = Start-Process -FilePath $resolvedExe -ArgumentList "`"$scanAnnounceDir`"" -Wait -PassThru
        $scanNotifMsg = $null
        $scanReceived = New-Object System.Collections.Generic.List[string]
        $scanDl = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $scanDl -and -not $scanNotifMsg) {
            foreach ($msg in $scanListener.DrainMessages()) {
                $scanReceived.Add($msg)
                if ($msg.Contains('5 files added')) {
                    $scanNotifMsg = $msg
                    break
                }
            }
            if (-not $scanNotifMsg) { Start-Sleep -Milliseconds 150 }
        }
        if (-not $scanNotifMsg) {
            $recText = if ($scanReceived.Count -eq 0) { '0 notifications' } else { ($scanReceived | ForEach-Object { "'$_'" }) -join ', ' }
            throw "[S4] Did not receive UIA notification containing '5 files added' after folder scan (received: $recText)."
        }
        Write-UiaLog "[S4] Scan completion UIA notification verified ('$scanNotifMsg')"
    }
    finally {
        $scanListener.Dispose()
    }

    Close-Cleanly -Proc $p4r -Hwnd $hwnd4r
    $s4SettingsOn = Get-Content (Join-Path $s4Profile 'settings.json') -Raw | ConvertFrom-Json
    if ($s4SettingsOn.ShowSeekBarBookmarkTicks -ne $true) {
        throw "[S4] Expected settings.json ShowSeekBarBookmarkTicks=true after re-enable, got $($s4SettingsOn.ShowSeekBarBookmarkTicks)."
    }
    $tickContrastStr = ([Math]::Min($tickContrastBefore, $tickContrastAfter)).ToString('F2', [System.Globalization.CultureInfo]::InvariantCulture)
    # 6) Damaged-profile recovery test: copy s4Profile, overwrite MediaFiles rootpage via Python sqlite3,
    #    relaunch with no video arg to verify recovery notice and .corrupt.* backup, then relaunch with the
    #    chaptered clip to verify both bookmarks and the resume position survived the rebuild.
    $s4CorruptProfile = Join-Path $workRoot 's4-corrupt-recovery'
    Copy-Item -Path $s4Profile -Destination $s4CorruptProfile -Recurse -Force
    $s4CorruptLog = Join-Path $s4CorruptProfile 'app.log'
    if (Test-Path $s4CorruptLog) { Remove-Item -LiteralPath $s4CorruptLog -Force }
    $s4CorruptDb = Join-Path $s4CorruptProfile 'playlist.db'
    $corruptPy = @'
import json, sqlite3, sys
db_path = sys.argv[1]
con = sqlite3.connect(db_path)
try:
    con.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    page_size = con.execute("PRAGMA page_size;").fetchone()[0]
    rows = con.execute("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;").fetchall()
    media_page = None
    other_pages = set()
    for name, rp in rows:
        if name.lower() == "mediafiles":
            media_page = int(rp)
        else:
            other_pages.add(int(rp))
    bm_rows = con.execute("SELECT Name, PositionMs FROM Bookmarks ORDER BY PositionMs ASC, Id ASC;").fetchall()
    pos_rows = con.execute("SELECT FilePath, PositionMs FROM PlaybackPositions ORDER BY FilePath ASC;").fetchall()
    media_count = con.execute("SELECT COUNT(*) FROM MediaFiles;").fetchone()[0]
    bm_count = len(bm_rows)
    pos_count = len(pos_rows)
finally:
    con.close()
if media_page is None or media_page <= 1 or media_page in other_pages:
    raise SystemExit(f"Invalid MediaFiles rootpage={media_page}, other={sorted(other_pages)}")
if media_count < 1:
    raise SystemExit(f"Expected >= 1 MediaFiles row before corruption, got {media_count}")
if bm_count < 2:
    raise SystemExit(f"Expected >= 2 Bookmarks rows before corruption, got {bm_count}")
if pos_count < 1:
    raise SystemExit(f"Expected >= 1 PlaybackPositions row before corruption, got {pos_count}")
with open(db_path, "r+b") as f:
    f.seek((media_page - 1) * page_size)
    f.write(b"\xff" * page_size)
    f.flush()
print(json.dumps({
    "page": media_page,
    "bookmarks": int(bm_count),
    "positions": int(pos_count),
    "bookmark_rows": [{"name": r[0], "pos_ms": int(r[1])} for r in bm_rows],
    "position_rows": [{"path": r[0], "pos_ms": int(r[1])} for r in pos_rows]
}))
'@
    $corruptInfoJson = ($corruptPy | & python - $s4CorruptDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($corruptInfoJson)) {
        throw "[S4] Failed to corrupt MediaFiles rootpage in $s4CorruptDb (exit=$LASTEXITCODE)."
    }
    $corruptInfo = $corruptInfoJson | ConvertFrom-Json
    $expectedBmRows = @($corruptInfo.bookmark_rows)
    $expectedPosRows = @($corruptInfo.position_rows)
    $expectedBmCount = [int]$corruptInfo.bookmarks
    $expectedPosCount = [int]$corruptInfo.positions
    $bmFormatClock = {
        param([long]$ms)
        if ($ms -lt 0) { $ms = 0 }
        $ts = [TimeSpan]::FromMilliseconds($ms)
        if ($ts.TotalHours -ge 1) {
            return ('{0:D2}:{1:D2}:{2:D2}' -f [long][Math]::Floor($ts.TotalHours), $ts.Minutes, $ts.Seconds)
        }
        return ('{0:D2}:{1:D2}' -f $ts.Minutes, $ts.Seconds)
    }
    $bm1RowMatch = $expectedBmRows | Where-Object { $_.name -eq $bm1Name } | Select-Object -First 1
    $bm2RowMatch = $expectedBmRows | Where-Object { $_.name -eq $bm2Name } | Select-Object -First 1
    if (-not $bm1RowMatch -or -not $bm2RowMatch) {
        throw "[S4] Could not find expected bookmark rows for '$bm1Name' and '$bm2Name' before corruption."
    }
    $bm1ExpectedClock = & $bmFormatClock ([long]$bm1RowMatch.pos_ms)
    $bm2ExpectedClock = & $bmFormatClock ([long]$bm2RowMatch.pos_ms)
    $bmPhrase = if ($expectedBmCount -eq 1) { '1 bookmark' } else { "$expectedBmCount bookmarks" }
    $posPhrase = if ($expectedPosCount -eq 1) { '1 resume position' } else { "$expectedPosCount resume positions" }
    Write-UiaLog "[S4] Corrupted MediaFiles rootpage=$($corruptInfo.page) in $s4CorruptProfile (expecting $bmPhrase, $posPhrase)"

    $s4CorruptLog = Join-Path (Join-Path $s4CorruptProfile 'Logs') 'app.log'
    if (Test-Path -LiteralPath $s4CorruptLog) { Remove-Item -LiteralPath $s4CorruptLog -Force }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4CorruptProfile, 'Process')
    $p4c = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4c)
    $hwnd4c = Wait-UntilReady -Proc $p4c -ProfileDir $s4CorruptProfile -TimeoutSeconds 60 -MinReadyCount 1
    $main4c = Get-MainAutomationElement -Hwnd $hwnd4c -ProcessId $p4c.Id
    $recoveryStatus = Wait-StatusBarContains -MainEl $main4c -Substring 'recovered' -TimeoutMs 10000 -Context 'corrupt DB recovery notice'
    if ($recoveryStatus.IndexOf($bmPhrase, [System.StringComparison]::OrdinalIgnoreCase) -lt 0 -or
        $recoveryStatus.IndexOf($posPhrase, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw "[S4] Recovery notice '$recoveryStatus' did not contain expected '$bmPhrase' and '$posPhrase'."
    }
    $corruptBackups = @(Get-ChildItem -Path $s4CorruptProfile -Filter 'playlist.db.corrupt.*' -ErrorAction SilentlyContinue)
    if ($corruptBackups.Count -lt 1) {
        throw "[S4] Expected quarantined playlist.db.corrupt.* file in $s4CorruptProfile."
    }
    Write-UiaLog "[S4] Corrupt DB recovery notice verified: '$recoveryStatus' (backups=$($corruptBackups.Count))"
    Close-Cleanly -Proc $p4c -Hwnd $hwnd4c

    $recoveredPosPy = @'
import json, sqlite3, sys
db_path = sys.argv[1]
con = sqlite3.connect(db_path)
try:
    bm = con.execute("SELECT Name, PositionMs FROM Bookmarks ORDER BY PositionMs ASC, Id ASC;").fetchall()
    pos = con.execute("SELECT FilePath, PositionMs FROM PlaybackPositions ORDER BY FilePath ASC;").fetchall()
finally:
    con.close()
print(json.dumps({
    "bookmark_rows": [{"name": r[0], "pos_ms": int(r[1])} for r in bm],
    "position_rows": [{"path": r[0], "pos_ms": int(r[1])} for r in pos]
}))
'@
    $recoveredJson = ($recoveredPosPy | & python - $s4CorruptDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($recoveredJson)) {
        throw "[S4] Failed to inspect rebuilt playlist.db after recovery (exit=$LASTEXITCODE)."
    }
    $recoveredInfo = $recoveredJson | ConvertFrom-Json
    $recoveredBmRows = @($recoveredInfo.bookmark_rows)
    $recoveredPosRows = @($recoveredInfo.position_rows)
    if ($recoveredBmRows.Count -ne $expectedBmRows.Count -or $recoveredPosRows.Count -ne $expectedPosRows.Count) {
        throw "[S4] Recovered DB counts mismatch: expected bm=$($expectedBmRows.Count) pos=$($expectedPosRows.Count), got bm=$($recoveredBmRows.Count) pos=$($recoveredPosRows.Count)."
    }
    for ($ri = 0; $ri -lt $expectedBmRows.Count; $ri++) {
        if ($recoveredBmRows[$ri].name -ne $expectedBmRows[$ri].name -or [long]$recoveredBmRows[$ri].pos_ms -ne [long]$expectedBmRows[$ri].pos_ms) {
            throw "[S4] Recovered bookmark[$ri] mismatch: expected ('$($expectedBmRows[$ri].name)', $($expectedBmRows[$ri].pos_ms)ms), got ('$($recoveredBmRows[$ri].name)', $($recoveredBmRows[$ri].pos_ms)ms)."
        }
    }
    $maxRecoveredPosMs = 0L
    for ($ri = 0; $ri -lt $expectedPosRows.Count; $ri++) {
        if ($recoveredPosRows[$ri].path -ne $expectedPosRows[$ri].path -or [long]$recoveredPosRows[$ri].pos_ms -ne [long]$expectedPosRows[$ri].pos_ms) {
            throw "[S4] Recovered position[$ri] mismatch: expected ('$($expectedPosRows[$ri].path)', $($expectedPosRows[$ri].pos_ms)ms), got ('$($recoveredPosRows[$ri].path)', $($recoveredPosRows[$ri].pos_ms)ms)."
        }
        if ([long]$recoveredPosRows[$ri].pos_ms -gt $maxRecoveredPosMs) {
            $maxRecoveredPosMs = [long]$recoveredPosRows[$ri].pos_ms
        }
    }
    if ($maxRecoveredPosMs -lt 5000) {
        throw "[S4] Recovered max resume position expected >= 5000ms, got ${maxRecoveredPosMs}ms."
    }
    $recoveredStats = "$($recoveredBmRows.Count)|$($recoveredPosRows.Count)|$maxRecoveredPosMs"

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4CorruptProfile, 'Process')
    $p4c2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$chapterVideo`"" -PassThru
    $spawnedProcs.Add($p4c2)
    $hwnd4c2 = Wait-UntilReady -Proc $p4c2 -ProfileDir $s4CorruptProfile -TimeoutSeconds 60 -MinReadyCount 2
    $main4c2 = Get-MainAutomationElement -Hwnd $hwnd4c2 -ProcessId $p4c2.Id
    $recHelpDl = [DateTime]::UtcNow.AddSeconds(20)
    $recHelpOk = $false
    while ([DateTime]::UtcNow -lt $recHelpDl) {
        $seekCondC = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
        $seekElC = $main4c2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCondC)
        if ($seekElC) {
            $helpC = [string]$seekElC.Current.HelpText
            if ($helpC.Contains($bm1Name) -or $helpC.Contains($bm2Name)) { $recHelpOk = $true; break }
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $recHelpOk) {
        throw "[S4] Relaunched clip on recovered profile did not expose '$bm1Name' or '$bm2Name' in Seek HelpText."
    }
    # Wait for playback to reach the recovered resume position before sending Shift+F2 so fast UIA startup
    # does not invoke Previous Bookmark while LibVLC is still at 00:00.
    $minRecElapsedSec = [Math]::Max(5, [int][Math]::Floor($maxRecoveredPosMs / 1000.0) - 2)
    $recPosDl = [DateTime]::UtcNow.AddSeconds(20)
    $recPosReached = $false
    $lastRecClock = '<none>'
    while ([DateTime]::UtcNow -lt $recPosDl) {
        $recEl = Get-ElapsedSecondsFromUi -MainEl $main4c2
        if ($null -ne $recEl) {
            $lastRecClock = $recEl.Raw
            if ($recEl.Elapsed -ge $minRecElapsedSec) { $recPosReached = $true; break }
        }
        Start-Sleep -Milliseconds 150
    }
    if (-not $recPosReached) {
        throw "[S4] Relaunched clip on recovered profile did not reach recovered resume position (>=${minRecElapsedSec}s; last clock=$lastRecClock, maxRecoveredPosMs=$maxRecoveredPosMs)."
    }
    Write-UiaLog "[S4] Recovered clip reached resume clock $lastRecClock (min=${minRecElapsedSec}s)"
    $stopBtn4c2 = $main4c2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
    if (-not $stopBtn4c2) { throw "[S4] Could not find 'Stop' button on recovered profile window." }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4c2)
    $stopBtn4c2.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendShiftKey(0x71) # Shift+F2
    $recJumpStatus = Wait-StatusBarContains -MainEl $main4c2 -Substring 'Jumped to bookmark: ' -Context 'recovered Shift+F2'
    if ($recJumpStatus.Contains("Jumped to bookmark: $bm2Name")) {
        Start-Sleep -Milliseconds 150
        [UiaWin32Helper]::SendShiftKey(0x71) # Shift+F2 -> bm1 (past 500ms back-tolerance)
        [void](Wait-StatusBarContains -MainEl $main4c2 -Substring "Jumped to bookmark: $bm1Name" -Context 'recovered Shift+F2 (2nd)')
    }
    elseif (-not $recJumpStatus.Contains("Jumped to bookmark: $bm1Name")) {
        throw "[S4] Recovered Shift+F2 jumped to unexpected bookmark status: '$recJumpStatus'."
    }
    $expectedRecH1 = "$bm1Name ($bm1ExpectedClock)"
    $recH1Ok = $false
    $recH1Dl = [DateTime]::UtcNow.AddSeconds(5)
    $lastRecH1 = ''
    while ([DateTime]::UtcNow -lt $recH1Dl) {
        if ($seekElC) {
            $lastRecH1 = [string]$seekElC.Current.HelpText
            if ($lastRecH1.Contains($expectedRecH1)) { $recH1Ok = $true; break }
        }
        Start-Sleep -Milliseconds 150
    }
    if (-not $recH1Ok) { throw "[S4] Recovered Seek HelpText after Shift+F2 missing exact '$expectedRecH1' (got '$lastRecH1')." }
    [UiaWin32Helper]::SendKey(0x71) # F2 -> Next Bookmark
    [void](Wait-StatusBarContains -MainEl $main4c2 -Substring "Jumped to bookmark: $bm2Name" -Context 'recovered F2')
    $expectedRecH2 = "$bm2Name ($bm2ExpectedClock)"
    $recH2Ok = $false
    $recH2Dl = [DateTime]::UtcNow.AddSeconds(5)
    $lastRecH2 = ''
    while ([DateTime]::UtcNow -lt $recH2Dl) {
        if ($seekElC) {
            $lastRecH2 = [string]$seekElC.Current.HelpText
            if ($lastRecH2.Contains($expectedRecH2)) { $recH2Ok = $true; break }
        }
        Start-Sleep -Milliseconds 150
    }
    if (-not $recH2Ok) { throw "[S4] Recovered Seek HelpText after F2 missing exact '$expectedRecH2' (got '$lastRecH2')." }

    # Open Manage Bookmarks on recovered profile and assert exact '<clock> - <name>' for every recovered bookmark.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4c2)
    $stopBtn4c2.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B -> Manage Bookmarks dialog
    $mgrBmWinC = $null
    $mgrBmDlC = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $mgrBmDlC) {
        $mgrBmWinC = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4c2.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4c2 -and $_.Title -eq 'Manage Bookmarks' } |
            Select-Object -First 1
        if ($mgrBmWinC) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mgrBmWinC) {
        throw "[S4] Recovered Ctrl+Shift+B did not open 'Manage Bookmarks' dialog within 8s."
    }
    Start-Sleep -Milliseconds 120
    $mgrBmElC = [System.Windows.Automation.AutomationElement]::FromHandle($mgrBmWinC.Hwnd)
    $bmListCondC = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmarks list')))
    $bmListElC = $null
    $bmListItemsC = @()
    $bmListDlC = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $bmListDlC) {
        $bmListElC = $mgrBmElC.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bmListCondC)
        if ($bmListElC) {
            $rawChildrenC = $bmListElC.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
            $nonScrollC = @()
            for ($ci = 0; $ci -lt $rawChildrenC.Count; $ci++) {
                $ch = $rawChildrenC.Item($ci)
                if ($ch.Current.ControlType -ne [System.Windows.Automation.ControlType]::ScrollBar) {
                    $nonScrollC += $ch
                }
            }
            if ($nonScrollC.Count -ge $expectedBmRows.Count) {
                $bmListItemsC = $nonScrollC
                break
            }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $bmListElC) {
        throw "[S4] Recovered Manage Bookmarks dialog did not expose 'Bookmarks list' UIA List within 5s."
    }
    if ($bmListItemsC.Count -ne $expectedBmRows.Count) {
        throw "[S4] Recovered Manage Bookmarks expected $($expectedBmRows.Count) ListItem(s), got $($bmListItemsC.Count)."
    }
    for ($bi = 0; $bi -lt $expectedBmRows.Count; $bi++) {
        $expClock = & $bmFormatClock ([long]$expectedBmRows[$bi].pos_ms)
        $expItemName = "$expClock - $($expectedBmRows[$bi].name)"
        $actItemName = [string]$bmListItemsC[$bi].Current.Name
        if ($actItemName -ne $expItemName) {
            throw "[S4] Recovered Manage Bookmarks item[$bi] mismatch: expected '$expItemName', got '$actItemName'."
        }
    }
    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWinC.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc -> close Manage Bookmarks
    Start-Sleep -Milliseconds 200

    Close-Cleanly -Proc $p4c2 -Hwnd $hwnd4c2
    Write-UiaLog "[S4] Corrupt DB recovery end-to-end verified (DB_RECOVERY_UIA_OK=True DB_RECOVERY_EXACT_TIMES_OK=True; stats=$recoveredStats)"
    Write-UiaLog "S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=$($s4Audit.Checked) UIA_EXCLUDED=$($s4Audit.ExcludedCount) UIA_UNNAMED=0 FOCUS_VERIFIED=$($s4Focus.Verified) FOCUS_TOTAL=$($s4Focus.Total) CHAPTERS_COUNT=$($chapListNames.Count) CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True CHAP_FOCUS_ASSERTED=True TOOLS_170_KB_OK=True DEINTERLACE_KB_OK=True BOOKMARKS_KB_OK=True BOOKMARK_NAV_KB_OK=True SEEK_BM_UIA_OK=True BM_ANNOUNCE_UIA_OK=True BOOKMARKS_LIST_UIA_OK=True SCAN_ANNOUNCE_UIA_OK=True GOTO_TIME_KB_OK=True GOTO_TIME_FFMPEG_OK=True SEEK_BM_TICKS_UIA_OK=True SEEK_BM_TICKS_CONTRAST=$tickContrastStr DB_RECOVERY_UIA_OK=True DB_RECOVERY_EXACT_TIMES_OK=True"

    } # sessions 1 to 4c

    if (Test-SessionSelected '4d') {
    # ================================================================
    # Session 4d: Playlist Undo (Ctrl+Z) — remove 500 of 1,000 entries and restore exact order, selection & bookmarks
    # ================================================================
    $sUndoProfile = Join-Path $workRoot 's_undo_profile'
    $sUndoMediaDir = Join-Path $workRoot 's_undo_media'
    New-Item -ItemType Directory -Force -Path $sUndoProfile, $sUndoMediaDir | Out-Null
    $undoBmVideo = Join-Path $sUndoMediaDir 'clip_0250_bm.mkv'
    [System.IO.File]::Copy($chapterVideo, $undoBmVideo, $true)
    $sUndoDb = Join-Path $sUndoProfile 'playlist.db'
    [System.IO.File]::Copy((Join-Path $s1Profile 'playlist.db'), $sUndoDb, $true)

    $seedUndoPy = @'
import json, os, sqlite3
db_path = os.environ['UIA_DB_PATH']
media_dir = os.environ['UIA_MEDIA_DIR']
bm_video = os.environ['UIA_BM_VIDEO']
con = sqlite3.connect(db_path)
try:
    cur = con.cursor()
    cur.execute('DELETE FROM MediaFiles')
    cur.execute('DELETE FROM Bookmarks')
    cur.execute('DELETE FROM PlaybackPositions')
    order = []
    rows = []
    for i in range(1000):
        r = (i * 37 + 13) % 1000
        if i == 250:
            fp = bm_video
            fn = os.path.basename(bm_video)
        else:
            fn = f'entry_{i:04d}_r{r:04d}.mp4'
            fp = os.path.join(media_dir, fn)
            with open(fp, 'wb'):
                pass
        order.append(fn)
        rows.append((fp, fn, media_dir, 24000, '2026-12-22T00:00:00.0000000Z', '', '', '', 1))
    cur.executemany(
        'INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (?,?,?,?,?,?,?,?,?)',
        rows
    )
    bm_rows = [
        (bm_video, 'Undo Mark A', 4000, '2026-12-22T00:00:00.0000000Z', ''),
        (bm_video, 'Undo Mark B', 12000, '2026-12-22T00:00:00.0000000Z', ''),
        (os.path.join(media_dir, order[100]), 'Removed Clip Mark', 2500, '2026-12-22T00:00:00.0000000Z', ''),
        (os.path.join(media_dir, order[750]), 'Kept Clip Mark', 6000, '2026-12-22T00:00:00.0000000Z', ''),
    ]
    cur.executemany(
        'INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (?,?,?,?,?)',
        bm_rows
    )
    con.commit()
finally:
    con.close()
print(json.dumps(order))
'@
    [Environment]::SetEnvironmentVariable('UIA_DB_PATH', $sUndoDb, 'Process')
    [Environment]::SetEnvironmentVariable('UIA_MEDIA_DIR', $sUndoMediaDir, 'Process')
    [Environment]::SetEnvironmentVariable('UIA_BM_VIDEO', $undoBmVideo, 'Process')
    $expectedUndoJson = ($seedUndoPy | & python -)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($expectedUndoJson)) {
        throw "[S4u] Failed to seed 1,000-entry undo playlist.db (exit=$LASTEXITCODE)."
    }
    $expectedUndoOrder = New-Object 'System.Collections.Generic.List[string]'
    foreach ($uItem in ($expectedUndoJson | ConvertFrom-Json)) { $expectedUndoOrder.Add([string]$uItem) }
    if ($expectedUndoOrder.Count -ne 1000) {
        throw "[S4u] Expected 1000 seeded playlist entries, got $($expectedUndoOrder.Count)."
    }

    $getPlaylistItems = {
        param($PlEl)
        $cond = New-Object System.Windows.Automation.OrCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        $raw = $PlEl.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
        $list = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        for ($idx = 0; $idx -lt $raw.Count; $idx++) {
            $list.Add($raw.Item($idx))
        }
        return ,$list
    }

    Write-UiaLog "Starting Session 4d (Playlist Undo Ctrl+Z — 500 of 1,000 entries) with MEDIAPLAYER_DATA_DIR=$sUndoProfile"
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $sUndoProfile, 'Process')
    $pUndo = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($pUndo)
    $hwndUndo = Wait-UntilReady -Proc $pUndo -ProfileDir $sUndoProfile -TimeoutSeconds 60
    $mainUndo = Get-MainAutomationElement -Hwnd $hwndUndo -ProcessId $pUndo.Id

    $plCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $plEl = $null
    $undoItems = $null
    $plDl = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $plDl) {
        $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
        if ($plEl) {
            $undoItems = & $getPlaylistItems $plEl
            if ($undoItems.Count -eq 1000) { break }
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $plEl -or $null -eq $undoItems -or $undoItems.Count -ne 1000) {
        $cnt = if ($undoItems) { $undoItems.Count } else { -1 }
        throw "[S4u] Expected 1000 UIA playlist items on load, got $cnt."
    }
    for ($ui = 0; $ui -lt 1000; $ui++) {
        $actName = [string]$undoItems[$ui].Current.Name
        if ($actName -ne $expectedUndoOrder[$ui]) {
            throw "[S4u] Initial UIA playlist order mismatch at index ${ui}: expected '$($expectedUndoOrder[$ui])', got '$actName'."
        }
    }

    # Select indices 100..599 (500 entries) via UIA SelectionItemPattern.
    $firstSelPat = $undoItems[100].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $firstSelPat.Select()
    for ($si = 101; $si -lt 600; $si++) {
        $selPat = $undoItems[$si].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $selPat.AddToSelection()
    }
    $plSelPattern = $plEl.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $preDeleteSel = $plSelPattern.Current.GetSelection()
    if ($preDeleteSel.Length -ne 500) {
        throw "[S4u] Expected 500 selected UIA items before Delete, got $($preDeleteSel.Length)."
    }

    # Focus playlist and press Delete (0x2E).
    Write-UiaLog "[S4u] Selected 500 items; sending Delete"
    [void][UiaWin32Helper]::SetForegroundWindow($hwndUndo)
    $plEl.SetFocus()
    Start-Sleep -Milliseconds 120
    $delSw = [System.Diagnostics.Stopwatch]::StartNew()
    [UiaWin32Helper]::SendKey(0x2E)
    [void](Wait-StatusBarContains -MainEl $mainUndo -Substring 'Removed 500 items from playlist' -TimeoutMs 10000 -Context 'S4u Delete')

    $delDl = [DateTime]::UtcNow.AddSeconds(10)
    $afterDelUiaCount = -1
    $afterDelDbCount = -1
    while ([DateTime]::UtcNow -lt $delDl) {
        $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
        if ($plEl) {
            $curItems = & $getPlaylistItems $plEl
            $afterDelUiaCount = $curItems.Count
        }
        $afterDelDbCount = [int](Invoke-SqliteQueryJson -DbPath $sUndoDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles WHERE InPlaylist=1').fetchone()[0])")
        if ($afterDelUiaCount -eq 500 -and $afterDelDbCount -eq 500) { break }
        Start-Sleep -Milliseconds 200
    }
    $delSw.Stop()
    $s4uDeleteMs = [int]$delSw.ElapsedMilliseconds
    if ($afterDelUiaCount -ne 500 -or $afterDelDbCount -ne 500) {
        throw "[S4u] After Delete expected UIA=500 and DB=500, got UIA=$afterDelUiaCount DB=$afterDelDbCount EXITED=$($pUndo.HasExited)."
    }

    $expectedAfterDeleteOrder = New-Object 'System.Collections.Generic.List[string]'
    for ($di = 0; $di -lt $curItems.Count; $di++) {
        $expectedAfterDeleteOrder.Add([string]$curItems[$di].Current.Name)
    }
    $expectedRemainingCount = $expectedUndoOrder.Count - 500
    if ($expectedAfterDeleteOrder.Count -ne $expectedRemainingCount) {
        throw "[S4u] Expected $expectedRemainingCount remaining items after Delete, got $($expectedAfterDeleteOrder.Count)."
    }
    $remIdx = 0
    for ($ei = 0; $ei -lt 1000; $ei++) {
        if ($ei -ge 100 -and $ei -lt 600) { continue }
        if ($expectedAfterDeleteOrder[$remIdx] -ne $expectedUndoOrder[$ei]) {
            throw "[S4u] Post-delete UIA order mismatch at index ${remIdx}: expected '$($expectedUndoOrder[$ei])', got '$($expectedAfterDeleteOrder[$remIdx])'."
        }
        $remIdx++
    }

    # Press Ctrl+Z (0x5A) to undo the 500-item removal.
    Write-UiaLog "[S4u] Delete verified (UIA=500, DB=500, ${s4uDeleteMs}ms); sending Ctrl+Z"
    [void][UiaWin32Helper]::SetForegroundWindow($hwndUndo)
    $plEl.SetFocus()
    Start-Sleep -Milliseconds 120
    $undoSw = [System.Diagnostics.Stopwatch]::StartNew()
    [UiaWin32Helper]::SendCtrlKey(0x5A)
    [void](Wait-StatusBarContains -MainEl $mainUndo -Substring 'Undid removal of 500 playlist items' -TimeoutMs 10000 -Context 'S4u Ctrl+Z')

    $restDl = [DateTime]::UtcNow.AddSeconds(10)
    $restoredItems = $null
    $afterUndoUiaCount = -1
    $afterUndoDbCount = -1
    while ([DateTime]::UtcNow -lt $restDl) {
        $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
        if ($plEl) {
            $restoredItems = & $getPlaylistItems $plEl
            $afterUndoUiaCount = $restoredItems.Count
        }
        $afterUndoDbCount = [int](Invoke-SqliteQueryJson -DbPath $sUndoDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles WHERE InPlaylist=1').fetchone()[0])")
        if ($afterUndoUiaCount -eq 1000 -and $afterUndoDbCount -eq 1000) { break }
        Start-Sleep -Milliseconds 200
    }
    $undoSw.Stop()
    $s4uUndoMs = [int]$undoSw.ElapsedMilliseconds
    if ($null -eq $restoredItems -or $afterUndoUiaCount -ne 1000 -or $afterUndoDbCount -ne 1000) {
        throw "[S4u] After Ctrl+Z expected UIA=1000 and DB=1000, got UIA=$afterUndoUiaCount DB=$afterUndoDbCount EXITED=$($pUndo.HasExited)."
    }

    # Verify exact restored order across all 1,000 UIA items.
    for ($ui = 0; $ui -lt 1000; $ui++) {
        $actName = [string]$restoredItems[$ui].Current.Name
        if ($actName -ne $expectedUndoOrder[$ui]) {
            throw "[S4u] Restored UIA playlist order mismatch at index ${ui}: expected '$($expectedUndoOrder[$ui])', got '$actName'."
        }
    }

    # Verify exact restored 500-item selection via UIA SelectionPattern.
    $plSelPattern = $plEl.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $postUndoSel = $plSelPattern.Current.GetSelection()
    if ($postUndoSel.Length -ne 500) {
        throw "[S4u] Expected 500 selected UIA items after Ctrl+Z, got $($postUndoSel.Length)."
    }
    $selNamesSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    for ($si = 0; $si -lt $postUndoSel.Length; $si++) {
        [void]$selNamesSet.Add([string]$postUndoSel[$si].Current.Name)
    }
    for ($ei = 100; $ei -lt 600; $ei++) {
        $expSel = $expectedUndoOrder[$ei]
        if (-not $selNamesSet.Contains($expSel)) {
            throw "[S4u] Restored selection missing expected item '$expSel' (index $ei)."
        }
    }

    # Verify all 4 bookmarks remain intact in SQLite.
    Write-UiaLog "[S4u] Ctrl+Z verified (UIA=1000, DB=1000, sel=500); checking bookmarks"
    $bmVerifyPy = @'
import json, sqlite3, sys
con = sqlite3.connect(sys.argv[1])
try:
    rows = con.execute('SELECT Name, PositionMs FROM Bookmarks ORDER BY Name ASC').fetchall()
finally:
    con.close()
print(json.dumps([{'name': r[0], 'pos_ms': int(r[1])} for r in rows]))
'@
    $bmAfterUndoJson = ($bmVerifyPy | & python - $sUndoDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($bmAfterUndoJson)) {
        throw "[S4u] Failed to query bookmarks after undo (exit=$LASTEXITCODE)."
    }
    $bmAfterUndo = New-Object 'System.Collections.Generic.List[object]'
    foreach ($bItem in ($bmAfterUndoJson | ConvertFrom-Json)) { $bmAfterUndo.Add($bItem) }
    if ($bmAfterUndo.Count -ne 4) {
        throw "[S4u] Expected 4 bookmarks preserved after undo, got $($bmAfterUndo.Count)."
    }
    $expBms = @(
        @{ name = 'Kept Clip Mark'; pos_ms = 6000L },
        @{ name = 'Removed Clip Mark'; pos_ms = 2500L },
        @{ name = 'Undo Mark A'; pos_ms = 4000L },
        @{ name = 'Undo Mark B'; pos_ms = 12000L }
    )
    for ($bi = 0; $bi -lt $expBms.Count; $bi++) {
        if ($bmAfterUndo[$bi].name -ne $expBms[$bi].name -or [long]$bmAfterUndo[$bi].pos_ms -ne $expBms[$bi].pos_ms) {
            throw "[S4u] Bookmark[$bi] mismatch after undo: expected '$($expBms[$bi].name)'@$($expBms[$bi].pos_ms), got '$($bmAfterUndo[$bi].name)'@$($bmAfterUndo[$bi].pos_ms)."
        }
    }

    # Play the restored bookmark clip (index 250, inside removed 500) and verify Manage Bookmarks UIA list.
    # Win32 SysListView32 SelectionItemPattern.Select() adds to multi-selection instead of clearing it,
    # so filter the playlist view to the single restored clip and select it via Home before pressing Enter.
    $mbCondU = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuBar)
    $mbElU = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Children, $mbCondU)
    $fltRootU = if ($mbElU) { $mbElU } else { $mainUndo }
    $fltEl = $fltRootU.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist metadata filter')))
    if (-not $fltEl) { throw "[S4u] Could not find 'Playlist metadata filter' box." }
    $fltSw = [System.Diagnostics.Stopwatch]::StartNew()
    $fltEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('clip_0250_bm.mkv')
    $fltDl = [DateTime]::UtcNow.AddSeconds(10)
    $filteredItems = $null
    while ([DateTime]::UtcNow -lt $fltDl) {
        try {
            $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
            if ($plEl) {
                $filteredItems = & $getPlaylistItems $plEl
                if ($filteredItems.Count -eq 1 -and [string]$filteredItems[0].Current.Name -eq 'clip_0250_bm.mkv') { break }
            }
        }
        catch { }
        Start-Sleep -Milliseconds 150
    }
    $fltSw.Stop()
    $s4uFilterMs = [int]$fltSw.ElapsedMilliseconds
    if (-not $plEl -or $null -eq $filteredItems -or $filteredItems.Count -ne 1 -or [string]$filteredItems[0].Current.Name -ne 'clip_0250_bm.mkv') {
        $fCnt = if ($null -ne $filteredItems) { $filteredItems.Count } else { -1 }
        throw "[S4u] Expected filtered playlist to show only 'clip_0250_bm.mkv', got count=$fCnt."
    }
    [void][UiaWin32Helper]::SetForegroundWindow($hwndUndo)
    $plEl.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x24) # Home -> single-select clip_0250_bm.mkv
    Start-Sleep -Milliseconds 120
    $plSelPattern = $plEl.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $singleSel = $plSelPattern.Current.GetSelection()
    if ($singleSel.Length -ne 1 -or [string]$singleSel[0].Current.Name -ne 'clip_0250_bm.mkv') {
        $gotSelName = if ($singleSel.Length -gt 0) { [string]$singleSel[0].Current.Name } else { '' }
        throw "[S4u] Expected single selection 'clip_0250_bm.mkv' before Enter, got count=$($singleSel.Length) first='$gotSelName'."
    }
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> play selected

    $seekCondU = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
    $seekUndoOk = $false
    $seekUndoDl = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $seekUndoDl) {
        $seekElU = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCondU)
        if ($seekElU) {
            $htU = [string]$seekElU.Current.HelpText
            if ($htU.Contains('Undo Mark A') -or $htU.Contains('Undo Mark B')) { $seekUndoOk = $true; break }
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $seekUndoOk) {
        throw "[S4u] Restored clip index 250 did not surface 'Undo Mark A'/'Undo Mark B' in Seek HelpText."
    }

    $stopBtnUndo = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
    if (-not $stopBtnUndo) { throw "[S4u] Could not find 'Stop' button on undo session window." }
    [void][UiaWin32Helper]::SetForegroundWindow($hwndUndo)
    $stopBtnUndo.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B -> Manage Bookmarks
    $mgrBmWinU = $null
    $mgrBmDlU = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $mgrBmDlU) {
        $mgrBmWinU = [UiaWin32Helper]::GetVisibleWindowsForProcess($pUndo.Id) |
            Where-Object { $_.Hwnd -ne $hwndUndo -and $_.Title -eq 'Manage Bookmarks' } |
            Select-Object -First 1
        if ($mgrBmWinU) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mgrBmWinU) {
        throw "[S4u] Ctrl+Shift+B did not open 'Manage Bookmarks' dialog in undo session."
    }
    $mgrBmElU = [System.Windows.Automation.AutomationElement]::FromHandle($mgrBmWinU.Hwnd)
    $bmListCondU = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmarks list')))
    $bmListElU = $null
    $bmListItemsU = @()
    $bmListDlU = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $bmListDlU) {
        $bmListElU = $mgrBmElU.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bmListCondU)
        if ($bmListElU) {
            $rawChildrenU = $bmListElU.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
            $nonScrollU = @()
            for ($ci = 0; $ci -lt $rawChildrenU.Count; $ci++) {
                $ch = $rawChildrenU.Item($ci)
                if ($ch.Current.ControlType -ne [System.Windows.Automation.ControlType]::ScrollBar) {
                    $nonScrollU += $ch
                }
            }
            if ($nonScrollU.Count -ge 2) { $bmListItemsU = $nonScrollU; break }
        }
        Start-Sleep -Milliseconds 100
    }
    if ($bmListItemsU.Count -ne 2 -or
        [string]$bmListItemsU[0].Current.Name -ne '00:04 - Undo Mark A' -or
        [string]$bmListItemsU[1].Current.Name -ne '00:12 - Undo Mark B') {
        $gotStr = ($bmListItemsU | ForEach-Object { [string]$_.Current.Name }) -join '; '
        throw "[S4u] Manage Bookmarks mismatch after undo (got: $gotStr)."
    }
    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWinU.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    Start-Sleep -Milliseconds 150

    # Verify DB rowid order matches full 1,000 items right after undo.
    $dbOrderPy = @'
import json, sqlite3, sys
con = sqlite3.connect(sys.argv[1])
try:
    rows = [r[0] for r in con.execute('SELECT Filename FROM MediaFiles WHERE InPlaylist = 1 ORDER BY rowid ASC').fetchall()]
finally:
    con.close()
print(json.dumps(rows))
'@
    $dbOrderUndoJson = ($dbOrderPy | & python - $sUndoDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($dbOrderUndoJson)) {
        throw "[S4u] Failed to query DB rowid order after undo (exit=$LASTEXITCODE)."
    }
    $dbOrderAfterUndo = New-Object 'System.Collections.Generic.List[string]'
    foreach ($dItem in ($dbOrderUndoJson | ConvertFrom-Json)) { $dbOrderAfterUndo.Add([string]$dItem) }
    if ($dbOrderAfterUndo.Count -ne 1000) {
        throw "[S4u] Expected 1000 DB rows after undo, got $($dbOrderAfterUndo.Count)."
    }
    for ($di = 0; $di -lt 1000; $di++) {
        if ($dbOrderAfterUndo[$di] -ne $expectedUndoOrder[$di]) {
            throw "[S4u] DB rowid order mismatch after undo at index ${di}: expected '$($expectedUndoOrder[$di])', got '$($dbOrderAfterUndo[$di])'."
        }
    }

    # Clear the filter and wait until all 1,000 items are visible again, then send Ctrl+Y (0x59) to redo the 500-item removal.
    $fltEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    $unfltDl = [DateTime]::UtcNow.AddSeconds(10)
    $unfltCount = -1
    while ([DateTime]::UtcNow -lt $unfltDl) {
        try {
            $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
            if ($plEl) {
                $unfltItems = & $getPlaylistItems $plEl
                $unfltCount = $unfltItems.Count
                if ($unfltCount -eq 1000) { break }
            }
        }
        catch { }
        Start-Sleep -Milliseconds 150
    }
    if ($unfltCount -ne 1000) {
        throw "[S4u] Clearing filter before Ctrl+Y did not restore 1000 visible items (got $unfltCount)."
    }

    Write-UiaLog "[S4u] Undo DB verified (1000 rows) and filter cleared; sending Ctrl+Y"
    [void][UiaWin32Helper]::SetForegroundWindow($hwndUndo)
    $plEl.SetFocus()
    Start-Sleep -Milliseconds 120
    $redoSw = [System.Diagnostics.Stopwatch]::StartNew()
    [UiaWin32Helper]::SendCtrlKey(0x59)
    [void](Wait-StatusBarContains -MainEl $mainUndo -Substring 'Redid removal of 500 playlist items' -TimeoutMs 10000 -Context 'S4u Ctrl+Y')

    $redoDl = [DateTime]::UtcNow.AddSeconds(10)
    $redoneItems = $null
    $afterRedoUiaCount = -1
    $afterRedoDbCount = -1
    while ([DateTime]::UtcNow -lt $redoDl) {
        $plEl = $mainUndo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond)
        if ($plEl) {
            $redoneItems = & $getPlaylistItems $plEl
            $afterRedoUiaCount = $redoneItems.Count
        }
        $afterRedoDbCount = [int](Invoke-SqliteQueryJson -DbPath $sUndoDb -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles WHERE InPlaylist=1').fetchone()[0])")
        if ($afterRedoUiaCount -eq 500 -and $afterRedoDbCount -eq 500) { break }
        Start-Sleep -Milliseconds 200
    }
    $redoSw.Stop()
    $s4uRedoMs = [int]$redoSw.ElapsedMilliseconds
    if ($null -eq $redoneItems -or $afterRedoUiaCount -ne 500 -or $afterRedoDbCount -ne 500) {
        throw "[S4u] After Ctrl+Y expected UIA=500 and DB=500, got UIA=$afterRedoUiaCount DB=$afterRedoDbCount EXITED=$($pUndo.HasExited)."
    }

    for ($ri = 0; $ri -lt 500; $ri++) {
        $actRedoName = [string]$redoneItems[$ri].Current.Name
        if ($actRedoName -ne $expectedAfterDeleteOrder[$ri]) {
            throw "[S4u] Redone UIA playlist order mismatch at index ${ri}: expected '$($expectedAfterDeleteOrder[$ri])', got '$actRedoName'."
        }
    }

    $bmAfterRedoJson = ($bmVerifyPy | & python - $sUndoDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($bmAfterRedoJson)) {
        throw "[S4u] Failed to query bookmarks after redo (exit=$LASTEXITCODE)."
    }
    $bmAfterRedo = New-Object 'System.Collections.Generic.List[object]'
    foreach ($bItem in ($bmAfterRedoJson | ConvertFrom-Json)) { $bmAfterRedo.Add($bItem) }
    if ($bmAfterRedo.Count -ne 4) {
        throw "[S4u] Expected 4 bookmarks preserved after redo, got $($bmAfterRedo.Count)."
    }

    Close-Cleanly -Proc $pUndo -Hwnd $hwndUndo

    # Verify DB rowid order persists cleanly after redo and shutdown.
    $dbOrderJson = ($dbOrderPy | & python - $sUndoDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($dbOrderJson)) {
        throw "[S4u] Failed to query DB rowid order after redo+close (exit=$LASTEXITCODE)."
    }
    $dbOrderAfter = New-Object 'System.Collections.Generic.List[string]'
    foreach ($dItem in ($dbOrderJson | ConvertFrom-Json)) { $dbOrderAfter.Add([string]$dItem) }
    if ($dbOrderAfter.Count -ne 500) {
        throw "[S4u] Expected 500 DB rows after redo+close, got $($dbOrderAfter.Count)."
    }
    for ($di = 0; $di -lt 500; $di++) {
        if ($dbOrderAfter[$di] -ne $expectedAfterDeleteOrder[$di]) {
            throw "[S4u] DB rowid order mismatch after redo+close at index ${di}: expected '$($expectedAfterDeleteOrder[$di])', got '$($dbOrderAfter[$di])'."
        }
    }
    Write-UiaLog "UNDO_PLAYLIST_UIA_OK=True ITEMS=1000 REMOVED=500 RESTORED=1000 REDONE=500 SELECTION_RESTORED=500 BOOKMARKS_INTACT=4 S4U_DELETE_MS=$s4uDeleteMs S4U_UNDO_MS=$s4uUndoMs S4U_REDO_MS=$s4uRedoMs S4U_FILTER_MS=$s4uFilterMs"
    Write-UiaLog "REDO_PLAYLIST_UIA_OK=True ITEMS=1000 REMOVED=500 RESTORED=1000 REDONE=500 BOOKMARKS_INTACT=4 S4U_REDO_MS=$s4uRedoMs"

    if ($OnlySession) {
        Write-UiaLog "SESSION4D_ONLY_PASS=True"
        return
    }

    # ================================================================
    # Session 4e: Play Next queue (Q) preserves sort order & filter via keyboard
    # ================================================================
    $sPnProfile = Join-Path $workRoot 's_playnext_profile'
    $sPnMediaDir = Join-Path $workRoot 's_playnext_media'
    New-Item -ItemType Directory -Force -Path $sPnProfile, $sPnMediaDir | Out-Null
    $pnFiles = @('alpha_match.mkv', 'beta_match.mkv', 'delta_match.mkv', 'gamma_match.mkv', 'other_skip.mkv')
    foreach ($fn in $pnFiles) {
        [System.IO.File]::Copy($sampleVideo, (Join-Path $sPnMediaDir $fn), $true)
    }
    $sPnDb = Join-Path $sPnProfile 'playlist.db'
    [System.IO.File]::Copy((Join-Path $s1Profile 'playlist.db'), $sPnDb, $true)
    $seedPnPy = @'
import os, sqlite3
db_path = os.environ['UIA_DB_PATH']
media_dir = os.environ['UIA_MEDIA_DIR']
files = ['alpha_match.mkv', 'beta_match.mkv', 'delta_match.mkv', 'gamma_match.mkv', 'other_skip.mkv']
con = sqlite3.connect(db_path)
try:
    cur = con.cursor()
    cur.execute('DELETE FROM MediaFiles')
    cur.execute('DELETE FROM Bookmarks')
    cur.execute('DELETE FROM PlaybackPositions')
    rows = [(os.path.join(media_dir, fn), fn, media_dir, 24000, '2026-12-22T00:00:00.0000000Z', '', '', '', 1) for fn in files]
    cur.executemany('INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (?,?,?,?,?,?,?,?,?)', rows)
    con.commit()
finally:
    con.close()
'@
    [Environment]::SetEnvironmentVariable('UIA_DB_PATH', $sPnDb, 'Process')
    [Environment]::SetEnvironmentVariable('UIA_MEDIA_DIR', $sPnMediaDir, 'Process')
    ($seedPnPy | & python -) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "[S4pn] Failed to seed Play Next playlist.db (exit=$LASTEXITCODE)." }

    $pnSettingsPath = Join-Path $sPnProfile 'settings.json'
    $pnSettings = @{ SettingsVersion = '11'; PlayOnAdd = $false; ResumePlayback = $false; VolumePercent = 0 } | ConvertTo-Json
    [System.IO.File]::WriteAllText($pnSettingsPath, $pnSettings, (New-Object System.Text.UTF8Encoding($false)))

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $sPnProfile, 'Process')
    $pPn = Start-Process -FilePath $ExePath -PassThru
    $spawnedProcs.Add($pPn)
    $hwndPn = Wait-UntilReady -Proc $pPn -ProfileDir $sPnProfile -Label 's4-playnext'
    $mainPn = [System.Windows.Automation.AutomationElement]::FromHandle($hwndPn)

    $plPnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $plPnEl = $null
    $pnItems = $null
    $pnDl = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $pnDl) {
        try {
            $plPnEl = $mainPn.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plPnCond)
            if ($plPnEl) {
                $pnItems = & $getPlaylistItems $plPnEl
                if ($pnItems -and $pnItems.Count -eq 5) { break }
            }
        }
        catch { }
        Start-Sleep -Milliseconds 150
    }
    if (-not $plPnEl -or $null -eq $pnItems -or $pnItems.Count -ne 5) {
        $cnt = if ($null -ne $pnItems) { $pnItems.Count } else { -1 }
        throw "[S4pn] Expected 5 loaded playlist entries, got $cnt."
    }

    # Sort descending by Display Name via keyboard: Alt+V -> Sort By -> Display Name -> Sort Descending.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    [UiaWin32Helper]::SendKey(0x1B)
    Start-Sleep -Milliseconds 60
    [UiaWin32Helper]::SendAltKey(0x56) # Alt+V -> View menu
    $viewPopup = $null
    $dlV = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dlV) {
        $pops = Get-PopupMenuItems -MainHwnd $hwndPn -ProcessId $pPn.Id -ExcludeHwnds $null
        $viewPopup = $pops | Where-Object { $_.Names -contains 'Sort By' } | Select-Object -First 1
        if ($viewPopup) { break }
        Start-Sleep -Milliseconds 80
    }
    if (-not $viewPopup) { throw "[S4pn] Alt+V did not open View menu containing 'Sort By'." }
    $sbIdx = [Array]::IndexOf([string[]]$viewPopup.Names, 'Sort By')
    for ($k = 0; $k -lt 20; $k++) {
        if ($viewPopup.Elements[$sbIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $viewPopup.Elements[$sbIdx] -ExpectedName 'Sort By' -ProcessId $pPn.Id -SessionLabel 'S4pn' -ActionLabel 'Right arrow'
    [UiaWin32Helper]::SendKey(0x27) # Right -> Sort By submenu

    $excl1 = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$excl1.Add($viewPopup.Hwnd)
    $sbPopup = $null
    $dlSb = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dlSb) {
        $pops = @(Get-PopupMenuItems -MainHwnd $hwndPn -ProcessId $pPn.Id -ExcludeHwnds $excl1)
        $sbPopup = $pops | Where-Object { $_.Names -contains 'Display Name' } | Select-Object -First 1
        if ($sbPopup) { break }
        Start-Sleep -Milliseconds 80
    }
    if (-not $sbPopup) { throw "[S4pn] Sort By submenu did not open with 'Display Name'." }
    $dnIdx = [Array]::IndexOf([string[]]$sbPopup.Names, 'Display Name')
    for ($k = 0; $k -lt 20; $k++) {
        if ($sbPopup.Elements[$dnIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $sbPopup.Elements[$dnIdx] -ExpectedName 'Display Name' -ProcessId $pPn.Id -SessionLabel 'S4pn' -ActionLabel 'Right arrow'
    [UiaWin32Helper]::SendKey(0x27) # Right -> Display Name sort options

    $excl2 = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
    [void]$excl2.Add($viewPopup.Hwnd)
    [void]$excl2.Add($sbPopup.Hwnd)
    $dnPopup = $null
    $dlDn = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $dlDn) {
        $pops = @(Get-PopupMenuItems -MainHwnd $hwndPn -ProcessId $pPn.Id -ExcludeHwnds $excl2)
        $dnPopup = $pops | Where-Object { $_.Names -contains 'Sort Descending' } | Select-Object -First 1
        if ($dnPopup) { break }
        Start-Sleep -Milliseconds 80
    }
    if (-not $dnPopup) { throw "[S4pn] Display Name sort submenu did not open with 'Sort Descending'." }
    $sdIdx = [Array]::IndexOf([string[]]$dnPopup.Names, 'Sort Descending')
    for ($k = 0; $k -lt 20; $k++) {
        if ($dnPopup.Elements[$sdIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    Assert-MenuItemFocused -TargetEl $dnPopup.Elements[$sdIdx] -ExpectedName 'Sort Descending' -ProcessId $pPn.Id -SessionLabel 'S4pn' -ActionLabel 'Enter'
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> Sort Descending

    $expectedDescAll = @('other_skip.mkv', 'gamma_match.mkv', 'delta_match.mkv', 'beta_match.mkv', 'alpha_match.mkv')
    $sortOk = $false
    $dlS = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlS) {
        try {
            $plPnEl = $mainPn.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plPnCond)
            if ($plPnEl) {
                $pnItems = & $getPlaylistItems $plPnEl
                if ($pnItems -and $pnItems.Count -eq 5) {
                    $gotNames = @()
                    for ($ri = 0; $ri -lt 5; $ri++) { $gotNames += [string]$pnItems[$ri].Current.Name }
                    if (($gotNames -join '|') -eq ($expectedDescAll -join '|')) { $sortOk = $true; break }
                }
            }
        }
        catch { }
        Start-Sleep -Milliseconds 120
    }
    if (-not $sortOk) { throw "[S4pn] Playlist did not sort descending by Display Name." }

    # Filter 'match' via Ctrl+F + ValuePattern.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    [UiaWin32Helper]::SendCtrlKey(0x46) # Ctrl+F
    Start-Sleep -Milliseconds 120
    $filterPnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist metadata filter')
    $filterPnEl = $mainPn.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $filterPnCond)
    if (-not $filterPnEl) { throw "[S4pn] Could not find 'Playlist metadata filter' textbox." }
    $filterPnVp = $filterPnEl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $filterPnVp.SetValue('match')

    $expectedDescFiltered = @('gamma_match.mkv', 'delta_match.mkv', 'beta_match.mkv', 'alpha_match.mkv')
    $assertFilteredOrder = {
        param($Stage)
        $dlA = [DateTime]::UtcNow.AddSeconds(3)
        $lastErr = $null
        while ([DateTime]::UtcNow -lt $dlA) {
            try {
                $curFilter = [string]$filterPnVp.Current.Value
                if ($curFilter -ne 'match') { throw "[S4pn][$Stage] Filter text changed unexpectedly to '$curFilter'." }
                $curPl = $mainPn.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plPnCond)
                if (-not $curPl) { throw "[S4pn][$Stage] Playlist element temporarily unavailable." }
                $curItems = & $getPlaylistItems $curPl
                if ($null -eq $curItems -or $curItems.Count -ne 4) {
                    $c = if ($null -ne $curItems) { $curItems.Count } else { -1 }
                    throw "[S4pn][$Stage] Expected 4 filtered rows, got $c."
                }
                $got = @()
                for ($ri = 0; $ri -lt 4; $ri++) { $got += [string]$curItems[$ri].Current.Name }
                if (($got -join '|') -ne ($expectedDescFiltered -join '|')) {
                    throw "[S4pn][$Stage] Filtered order changed: expected '$($expectedDescFiltered -join ',')', got '$($got -join ',')'."
                }
                return
            }
            catch {
                $lastErr = $_
                Start-Sleep -Milliseconds 100
            }
        }
        throw $lastErr
    }
    $filtOk = $false
    $dlF = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlF) {
        try {
            $plPnEl = $mainPn.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plPnCond)
            if ($plPnEl) {
                $pnItems = & $getPlaylistItems $plPnEl
                if ($pnItems -and $pnItems.Count -eq 4) {
                    $gotNames = @()
                    for ($ri = 0; $ri -lt 4; $ri++) { $gotNames += [string]$pnItems[$ri].Current.Name }
                    if (($gotNames -join '|') -eq ($expectedDescFiltered -join '|')) { $filtOk = $true; break }
                }
            }
        }
        catch { }
        Start-Sleep -Milliseconds 120
    }
    if (-not $filtOk) { throw "[S4pn] Filtered playlist did not show expected 4 descending rows." }

    $waitTitleStartsWith = {
        param($Prefix, $Stage)
        $dlT = [DateTime]::UtcNow.AddSeconds(15)
        while ([DateTime]::UtcNow -lt $dlT) {
            $t = [string]$mainPn.Current.Name
            if ($t.StartsWith($Prefix, [StringComparison]::OrdinalIgnoreCase)) { return }
            Start-Sleep -Milliseconds 150
        }
        throw "[S4pn][$Stage] Window title did not start with '$Prefix' (got '$([string]$mainPn.Current.Name)')."
    }

    # Start playing first visible item (gamma_match.mkv).
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    $plPnEl.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x24) # Home
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x0D) # Enter
    & $waitTitleStartsWith 'gamma_match.mkv' 'PlayFirst'

    # Move down 3x to alpha_match.mkv, verify single selection, press Q.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    $plPnEl.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x24) # Home
    Start-Sleep -Milliseconds 60
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 50
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 50
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 80
    $pnSelPat = $plPnEl.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $sel1 = $pnSelPat.Current.GetSelection()
    if ($sel1.Length -ne 1 -or [string]$sel1[0].Current.Name -ne 'alpha_match.mkv') {
        $gn = if ($sel1.Length -gt 0) { [string]$sel1[0].Current.Name } else { '' }
        throw "[S4pn] Expected single selection 'alpha_match.mkv', got count=$($sel1.Length) name='$gn'."
    }
    [UiaWin32Helper]::SendKey(0x51) # Q
    [void](Wait-StatusBarContains -MainEl $mainPn -Substring 'alpha_match.mkv' -Context 'Queue alpha_match.mkv')

    # Move up 1x to beta_match.mkv, verify single selection, press Q.
    [UiaWin32Helper]::SendKey(0x26); Start-Sleep -Milliseconds 80
    $sel2 = $pnSelPat.Current.GetSelection()
    if ($sel2.Length -ne 1 -or [string]$sel2[0].Current.Name -ne 'beta_match.mkv') {
        $gn = if ($sel2.Length -gt 0) { [string]$sel2[0].Current.Name } else { '' }
        throw "[S4pn] Expected single selection 'beta_match.mkv', got count=$($sel2.Length) name='$gn'."
    }
    [UiaWin32Helper]::SendKey(0x51) # Q
    [void](Wait-StatusBarContains -MainEl $mainPn -Substring 'beta_match.mkv' -Context 'Queue beta_match.mkv')

    # Verify Playback > Play Next Queue submenu lists both queued items in FIFO order.
    Test-PlaybackSubmenuByKeyboard -Hwnd $hwndPn -PidVal $pPn.Id -MainEl $mainPn -SubmenuName 'Play Next Queue' -ExpectedChildNames @('Queue Selected to Play Next', 'Clear Play Next Queue', '1. alpha_match.mkv', '2. beta_match.mkv') -SessionLabel 'S4pn'

    # Press N -> alpha_match.mkv, verify sort & filter unchanged.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    $plPnEl.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x4E) # N
    & $waitTitleStartsWith 'alpha_match.mkv' 'Next1QueuedAlpha'
    & $assertFilteredOrder 'AfterNext1'

    # Press N -> beta_match.mkv, verify sort & filter unchanged.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    $plPnEl.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x4E) # N
    & $waitTitleStartsWith 'beta_match.mkv' 'Next2QueuedBeta'
    & $assertFilteredOrder 'AfterNext2'

    # Press N (queue empty) -> resumes normal filtered descending order after beta_match.mkv = alpha_match.mkv.
    [void][UiaWin32Helper]::SetForegroundWindow($hwndPn)
    $plPnEl.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x4E) # N
    & $waitTitleStartsWith 'alpha_match.mkv' 'Next3NormalOrder'
    & $assertFilteredOrder 'AfterNext3'

    Close-Cleanly -Proc $pPn -Hwnd $hwndPn
    Write-UiaLog "PLAY_NEXT_UIA_OK=True QUEUED=2 ORDER_UNCHANGED=True FILTER_UNCHANGED=True"
    } # sessions 4d and 4e

    if (Test-SessionSelected '4f') {
    # ================================================================
    # Session 4f: Packaged-exe checks for remembered tracks/delays,
    # 200-char bookmark scrolling (real mouse & keyboard), and chapter export
    # ================================================================
    $s4fProfile = Join-Path $workRoot 's_114_features_profile'
    $s4fMediaDir = Join-Path $workRoot 's_114_features_media'
    New-Item -ItemType Directory -Force -Path $s4fProfile, $s4fMediaDir | Out-Null

    $subEng = Join-Path $s4fMediaDir 'sub_eng.srt'
    $subSpa = Join-Path $s4fMediaDir 'sub_spa.srt'
    $utf8NoBom4f = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($subEng, "1`n00:00:00,000 --> 00:00:18,000`nEnglish line`n", $utf8NoBom4f)
    [System.IO.File]::WriteAllText($subSpa, "1`n00:00:00,000 --> 00:00:18,000`nLinea espanola`n", $utf8NoBom4f)
    $multiTrackVideo = Join-Path $s4fMediaDir 'uia_multitrack.mkv'

    Write-UiaLog "[S4f] Generating 20s multi-track synthetic MKV (2 audio, 2 subtitle tracks)..."
    & $ffmpegCmd.Source -y -hide_banner -loglevel error `
        -f lavfi -i 'testsrc=size=160x120:rate=5:duration=20' `
        -f lavfi -i 'sine=frequency=440:duration=20' `
        -f lavfi -i 'sine=frequency=660:duration=20' `
        -i $subEng -i $subSpa `
        -map 0:v -map 1:a -map 2:a -map 3:s -map 4:s `
        -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 5 -keyint_min 5 `
        -c:a aac -c:s subrip `
        -metadata:s:a:0 language=eng -metadata:s:a:0 title=English `
        -metadata:s:a:1 language=fra -metadata:s:a:1 title=French `
        -metadata:s:s:0 language=eng -metadata:s:s:0 title=English `
        -metadata:s:s:1 language=spa -metadata:s:s:1 title=Spanish `
        $multiTrackVideo
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $multiTrackVideo)) {
        throw "[S4f] ffmpeg failed to generate multi-track clip at $multiTrackVideo."
    }

    $ffprobeCmd4f = Get-Command ffprobe -ErrorAction SilentlyContinue
    if (-not $ffprobeCmd4f) {
        $probeCandidate = Join-Path (Split-Path -Parent $ffmpegCmd.Source) 'ffprobe.exe'
        if (Test-Path $probeCandidate) { $ffprobeCmd4f = [PSCustomObject]@{ Source = $probeCandidate } }
        else { throw "[S4f] ffprobe.exe not found on PATH or beside ffmpeg.exe." }
    }

    function Open-NamedPlaybackSubmenuByKeyboard {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$SubmenuName)
        $playBtn = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
        if ($playBtn) {
            [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
            try { $playBtn.SetFocus() } catch { }
            Start-Sleep -Milliseconds 60
        }
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> Playback menu

        $pbPopup = $null
        $dl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $dl) {
            $popups = Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null
            $pbPopup = $popups | Where-Object { $_.Names -contains $SubmenuName } | Select-Object -First 1
            if ($pbPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $pbPopup) {
            throw "[S4f] Alt+P did not open Playback dropdown containing '$SubmenuName'."
        }

        $idx = -1
        for ($i = 0; $i -lt $pbPopup.Names.Count; $i++) {
            if ($pbPopup.Names[$i] -eq $SubmenuName) { $idx = $i; break }
        }
        for ($k = 0; $k -lt 30; $k++) {
            if ($pbPopup.Elements[$idx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 50
        }
        Assert-MenuItemFocused -TargetEl $pbPopup.Elements[$idx] -ExpectedName $SubmenuName -ProcessId $PidVal -SessionLabel 'S4f' -ActionLabel 'Right arrow'
        Start-Sleep -Milliseconds 120
        [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT

        $exclude = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$exclude.Add($pbPopup.Hwnd)
        $subPopup = $null
        $subDl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $subDl) {
            $popups = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $exclude)
            $subPopup = $popups | Select-Object -First 1
            if ($subPopup) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $subPopup) {
            throw "[S4f] Right arrow on '$SubmenuName' did not open its submenu."
        }
        return $subPopup
    }

    function Invoke-NamedSubmenuItemByKeyboard {
        param([object]$SubPopup, [string]$MatchPattern, [int]$PidVal)
        $targetIdx = -1
        for ($i = 0; $i -lt $SubPopup.Names.Count; $i++) {
            if ($SubPopup.Names[$i] -like $MatchPattern) { $targetIdx = $i; break }
        }
        if ($targetIdx -lt 0) {
            throw "[S4f] Submenu item matching '$MatchPattern' not found (items: $($SubPopup.Names -join ', '))."
        }
        if (-not $SubPopup.Elements[$targetIdx].Current.IsEnabled) {
            throw "[S4f] Submenu item '$($SubPopup.Names[$targetIdx])' is disabled."
        }
        for ($k = 0; $k -lt 20; $k++) {
            if ($SubPopup.Elements[$targetIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 50
        }
        Assert-MenuItemFocused -TargetEl $SubPopup.Elements[$targetIdx] -ExpectedName $SubPopup.Names[$targetIdx] -ProcessId $PidVal -SessionLabel 'S4f' -ActionLabel 'Enter'
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendKey(0x0D) # VK_RETURN
    }

    function Test-MenuItemChecked {
        param([System.Windows.Automation.AutomationElement]$ItemEl)
        $tpObj = $null
        if ($ItemEl.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tpObj)) {
            return ($tpObj.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On)
        }
        return $null
    }

    # --- Part 1: Remembered tracks & delays across restart ---
    Write-UiaLog "[S4f] Launching packaged exe #1 with multi-track MKV..."
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4fProfile, 'Process')
    $p4f1 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$multiTrackVideo`"" -PassThru
    $spawnedProcs.Add($p4f1)
    $hwnd4f1 = Wait-UntilReady -Proc $p4f1 -ProfileDir $s4fProfile -TimeoutSeconds 60
    $main4f1 = Get-MainAutomationElement -Hwnd $hwnd4f1 -ProcessId $p4f1.Id

    $t4f1Dl = [DateTime]::UtcNow.AddSeconds(15)
    $t4f1 = $null
    while ([DateTime]::UtcNow -lt $t4f1Dl) {
        $t4f1 = Get-ElapsedSecondsFromUi -MainEl $main4f1
        if ($t4f1.Elapsed -ge 1) { break }
        Start-Sleep -Milliseconds 200
    }
    if (-not $t4f1 -or $t4f1.Elapsed -lt 1) {
        throw "[S4f] Multi-track MKV did not advance to >= 1s playback in launch #1 (raw='$($t4f1.Raw)')."
    }

    $audioSub1 = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4f1 -PidVal $p4f1.Id -MainEl $main4f1 -SubmenuName 'Audio Track'
    if (-not ($audioSub1.Names | Where-Object { $_ -like '*English*' }) -or -not ($audioSub1.Names | Where-Object { $_ -like '*French*' })) {
        throw "[S4f] Expected both English and French audio tracks, got: $($audioSub1.Names -join ', ')"
    }
    Invoke-NamedSubmenuItemByKeyboard -SubPopup $audioSub1 -MatchPattern '*French*' -PidVal $p4f1.Id
    [void](Wait-StatusBarContains -MainEl $main4f1 -Substring 'Audio track selected' -Context 'Select French audio')

    $subSub1 = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4f1 -PidVal $p4f1.Id -MainEl $main4f1 -SubmenuName 'Subtitles'
    if (-not ($subSub1.Names | Where-Object { $_ -like '*English*' }) -or -not ($subSub1.Names | Where-Object { $_ -like '*Spanish*' })) {
        throw "[S4f] Expected both English and Spanish subtitle tracks, got: $($subSub1.Names -join ', ')"
    }
    Invoke-NamedSubmenuItemByKeyboard -SubPopup $subSub1 -MatchPattern '*Spanish*' -PidVal $p4f1.Id
    [void](Wait-StatusBarContains -MainEl $main4f1 -Substring 'Subtitle track selected' -Context 'Select Spanish subtitle')

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4f1)
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendKey(0x4B) # K -> Audio delay +50 ms
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendKey(0x4B) # K -> Audio delay +100 ms
    [void](Wait-StatusBarContains -MainEl $main4f1 -Substring 'Audio +100 ms' -Context 'Audio delay +100 ms')
    [UiaWin32Helper]::SendKey(0x48) # H -> Subtitle delay +50 ms
    [void](Wait-StatusBarContains -MainEl $main4f1 -Substring 'Sub +50 ms' -Context 'Subtitle delay +50 ms')

    Close-Cleanly -Proc $p4f1 -Hwnd $hwnd4f1

    $s4fDb = Join-Path $s4fProfile 'playlist.db'
    $tpJson = & $pythonCmd.Source -c "import json, sqlite3, sys; con = sqlite3.connect(sys.argv[1]); r = con.execute('SELECT AudioTrackName, SubtitleTrackName, AudioDelayMs, SubtitleDelayMs FROM MediaTrackPreferences LIMIT 1').fetchone(); con.close(); print(json.dumps(None if r is None else {'audio': r[0], 'sub': r[1], 'adelay': r[2], 'sdelay': r[3]}))" $s4fDb
    if ($LASTEXITCODE -ne 0) { throw "[S4f] Failed to query MediaTrackPreferences." }
    $tpRow = $tpJson | ConvertFrom-Json
    if (-not $tpRow -or $tpRow.audio -notlike '*French*' -or $tpRow.sub -notlike '*Spanish*' -or [int]$tpRow.adelay -ne 100 -or [int]$tpRow.sdelay -ne 50) {
        throw "[S4f] Unexpected persisted MediaTrackPreferences: $tpJson"
    }
    Write-UiaLog "[S4f] Persisted MediaTrackPreferences verified: $tpJson"

    Write-UiaLog "[S4f] Relaunching packaged exe #2 to verify restored tracks/delays..."
    $s4fLog = Join-Path $s4fProfile 'Logs\app.log'
    if (Test-Path $s4fLog) { Remove-Item $s4fLog -Force -ErrorAction SilentlyContinue }
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4fProfile, 'Process')
    $p4f2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$multiTrackVideo`"" -PassThru
    $spawnedProcs.Add($p4f2)
    $hwnd4f2 = Wait-UntilReady -Proc $p4f2 -ProfileDir $s4fProfile -TimeoutSeconds 60
    $main4f2 = Get-MainAutomationElement -Hwnd $hwnd4f2 -ProcessId $p4f2.Id

    $restoreDl = [DateTime]::UtcNow.AddSeconds(15)
    $delaysRestored = $false
    while ([DateTime]::UtcNow -lt $restoreDl) {
        $sbJoined = (Get-StatusBarTexts -MainEl $main4f2) -join ' | '
        $t4f2 = Get-ElapsedSecondsFromUi -MainEl $main4f2
        if ($t4f2.Elapsed -ge 1 -and $sbJoined -like '*Sub +50 ms*' -and $sbJoined -like '*Audio +100 ms*') {
            $delaysRestored = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $delaysRestored) {
        $sbNow = (Get-StatusBarTexts -MainEl $main4f2) -join ' | '
        throw "[S4f] Delays were not restored in status bar after restart (saw: $sbNow)."
    }

    $audioSub2 = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4f2 -PidVal $p4f2.Id -MainEl $main4f2 -SubmenuName 'Audio Track'
    $frIdx = -1; $enAudioIdx = -1
    for ($i = 0; $i -lt $audioSub2.Names.Count; $i++) {
        if ($audioSub2.Names[$i] -like '*French*') { $frIdx = $i }
        if ($audioSub2.Names[$i] -like '*English*') { $enAudioIdx = $i }
    }
    if ($frIdx -lt 0 -or $enAudioIdx -lt 0) { throw "[S4f] Audio tracks missing after restart: $($audioSub2.Names -join ', ')" }
    $frChecked = Test-MenuItemChecked -ItemEl $audioSub2.Elements[$frIdx]
    $enAudioChecked = Test-MenuItemChecked -ItemEl $audioSub2.Elements[$enAudioIdx]
    [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 80; [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 120
    if ($frChecked -ne $true -or $enAudioChecked -eq $true) {
        $frPats = ($audioSub2.Elements[$frIdx].GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ','
        throw "[S4f] Expected French audio checked after restart (French=$frChecked, English=$enAudioChecked, patterns=$frPats)."
    }

    $subSub2 = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4f2 -PidVal $p4f2.Id -MainEl $main4f2 -SubmenuName 'Subtitles'
    $spIdx = -1; $enSubIdx = -1
    for ($i = 0; $i -lt $subSub2.Names.Count; $i++) {
        if ($subSub2.Names[$i] -like '*Spanish*') { $spIdx = $i }
        if ($subSub2.Names[$i] -like '*English*') { $enSubIdx = $i }
    }
    if ($spIdx -lt 0 -or $enSubIdx -lt 0) { throw "[S4f] Subtitle tracks missing after restart: $($subSub2.Names -join ', ')" }
    $spChecked = Test-MenuItemChecked -ItemEl $subSub2.Elements[$spIdx]
    $enSubChecked = Test-MenuItemChecked -ItemEl $subSub2.Elements[$enSubIdx]
    [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 80; [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 120
    if ($spChecked -ne $true -or $enSubChecked -eq $true) {
        $spPats = ($subSub2.Elements[$spIdx].GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ','
        throw "[S4f] Expected Spanish subtitle checked after restart (Spanish=$spChecked, English=$enSubChecked, patterns=$spPats)."
    }
    Write-UiaLog "REMEMBERED_TRACKS_UIA_OK=True AUDIO=French SUBTITLE=Spanish AUDIO_DELAY_MS=100 SUBTITLE_DELAY_MS=50"

    # --- Part 2: 200-char bookmark scrolled with real mouse & keyboard input ---
    $bm200 = 'LONG200_' + ('B' * 184) + '_END200!'
    if ($bm200.Length -ne 200) { throw "[S4f] Expected 200-char bookmark name, got $($bm200.Length)." }

    function Add-S4fBookmarkByKeyboard {
        param([string]$BookmarkName, [string]$Label)
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4f2)
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendCtrlKey(0x44) # Ctrl+D -> Add Bookmark
        $addWin = $null
        $addDl = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $addDl) {
            $addWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4f2.Id) |
                Where-Object { $_.Hwnd -ne $hwnd4f2 -and $_.Title -eq 'Add Bookmark' } |
                Select-Object -First 1
            if ($addWin) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $addWin) { throw "[S4f] Ctrl+D did not open 'Add Bookmark' ($Label)." }
        Start-Sleep -Milliseconds 120
        $addEl = [System.Windows.Automation.AutomationElement]::FromHandle($addWin.Hwnd)
        $nbCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmark name')))
        $nb = $addEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nbCond)
        if (-not $nb) { throw "[S4f] Could not find 'Bookmark name' Edit box ($Label)." }
        $nb.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($BookmarkName)
        Start-Sleep -Milliseconds 80
        [void][UiaWin32Helper]::SetForegroundWindow($addWin.Hwnd)
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        [void](Wait-StatusBarContains -MainEl $main4f2 -Substring 'Added bookmark:' -Context "Add bookmark $Label")
    }

    Add-S4fBookmarkByKeyboard -BookmarkName $bm200 -Label '200char'
    Start-Sleep -Seconds 2
    Add-S4fBookmarkByKeyboard -BookmarkName 'Chapter Two Export' -Label 'second'

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4f2)
    [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B -> Manage Bookmarks
    $mgrBmWin4f = $null
    $mgrBmDl4f = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $mgrBmDl4f) {
        $mgrBmWin4f = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4f2.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4f2 -and $_.Title -eq 'Manage Bookmarks' } |
            Select-Object -First 1
        if ($mgrBmWin4f) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mgrBmWin4f) { throw "[S4f] Ctrl+Shift+B did not open 'Manage Bookmarks'." }
    Start-Sleep -Milliseconds 150
    $mgrBmEl4f = [System.Windows.Automation.AutomationElement]::FromHandle($mgrBmWin4f.Hwnd)
    $bmListCond4f = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmarks list')))
    $bmListEl4f = $null
    $bmItems4f = @()
    $liCond4f = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $listDl4f = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $listDl4f) {
        $bmListEl4f = $mgrBmEl4f.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bmListCond4f)
        if ($bmListEl4f) {
            $bmItems4f = @($bmListEl4f.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond4f))
            if ($bmItems4f.Count -eq 2) { break }
        }
        Start-Sleep -Milliseconds 120
    }
    if (-not $bmListEl4f -or $bmItems4f.Count -ne 2) {
        throw "[S4f] Expected 2 items in Manage Bookmarks list, got $($bmItems4f.Count)."
    }
    $bmItemNames4f = @($bmItems4f | ForEach-Object { [string]$_.Current.Name })
    if (-not ($bmItemNames4f | Where-Object { $_.Contains($bm200) }) -or -not ($bmItemNames4f | Where-Object { $_.Contains('Chapter Two Export') })) {
        throw "[S4f] Manage Bookmarks items missing expected names: $($bmItemNames4f -join ' || ')"
    }

    $listHwnd4f = [IntPtr]$bmListEl4f.Current.NativeWindowHandle
    [int]$nPos0 = 0; [int]$nMax0 = 0; [uint32]$nPage0 = 0
    if (-not [UiaWin32Helper]::GetHorizontalScrollInfo($listHwnd4f, [ref]$nPos0, [ref]$nMax0, [ref]$nPage0)) {
        throw "[S4f] GetHorizontalScrollInfo failed on Bookmarks list."
    }
    if ($nMax0 -le [int]$nPage0) {
        throw "[S4f] Expected horizontal overflow for 200-char bookmark name (nMax=$nMax0, nPage=$nPage0)."
    }
    if ($nPos0 -ne 0) {
        throw "[S4f] Expected initial horizontal scroll offset 0, got $nPos0."
    }

    $waitScrollPos = {
        param([scriptblock]$Pred, [string]$Label)
        $dl = [DateTime]::UtcNow.AddSeconds(2)
        [int]$p = 0; [int]$m = 0; [uint32]$pg = 0
        while ([DateTime]::UtcNow -lt $dl) {
            if ([UiaWin32Helper]::GetHorizontalScrollInfo($listHwnd4f, [ref]$p, [ref]$m, [ref]$pg)) {
                if (& $Pred $p $m $pg) { return $p }
            }
            Start-Sleep -Milliseconds 60
        }
        throw "[S4f] Horizontal scroll check '$Label' timed out (pos=$p, max=$m, page=$pg)."
    }

    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWin4f.Hwnd)
    $bmListEl4f.SetFocus()
    $focusOk4f = $false
    $focusDl4f = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $focusDl4f) {
        if ($bmListEl4f.Current.HasKeyboardFocus -or (@($bmItems4f | Where-Object { $_.Current.HasKeyboardFocus }).Count -gt 0)) {
            $focusOk4f = $true
            break
        }
        Start-Sleep -Milliseconds 60
    }
    if (-not $focusOk4f) {
        $fe = [System.Windows.Automation.AutomationElement]::FocusedElement
        $feInfo = if ($fe) { "$($fe.Current.ControlType.ProgrammaticName):'$($fe.Current.Name)'" } else { 'null' }
        throw "[S4f] Bookmarks list did not receive keyboard focus (focused=$feInfo)."
    }

    # Keyboard horizontal scrolling
    [UiaWin32Helper]::SendKey(0x27) # Right
    $kbRightPos = & $waitScrollPos { param($p,$m,$pg) $p -gt 0 } 'VK_RIGHT'
    [UiaWin32Helper]::SendCtrlKey(0x27) # Ctrl+Right
    $kbCtrlRightPos = & $waitScrollPos { param($p,$m,$pg) $p -gt $kbRightPos } 'Ctrl+Right'
    [UiaWin32Helper]::SendShiftKey(0x23) # Shift+End
    $kbEndPos = & $waitScrollPos { param($p,$m,$pg) $p -ge ($m - [int]$pg) -and $p -ge $kbCtrlRightPos } 'Shift+End'
    [UiaWin32Helper]::SendShiftKey(0x24) # Shift+Home
    [void](& $waitScrollPos { param($p,$m,$pg) $p -eq 0 } 'Shift+Home')

    # Real mouse horizontal scrolling
    $rect4f = $bmListEl4f.Current.BoundingRectangle
    $cx4f = [int][Math]::Round($rect4f.Left + ($rect4f.Width / 2.0))
    $cy4f = [int][Math]::Round($rect4f.Top + ($rect4f.Height / 2.0))
    [UiaWin32Helper]::SendMouseShiftWheel($cx4f, $cy4f, -120)
    $mouseShiftRightPos = & $waitScrollPos { param($p,$m,$pg) $p -gt 0 } 'Mouse Shift+Wheel right'
    [UiaWin32Helper]::SendMouseHWheel($cx4f, $cy4f, 120)
    $mouseHWheelPos = & $waitScrollPos { param($p,$m,$pg) $p -gt $mouseShiftRightPos } 'Mouse HWHEEL right'
    [UiaWin32Helper]::SendMouseShiftWheel($cx4f, $cy4f, 120)
    $mouseShiftBackPos = & $waitScrollPos { param($p,$m,$pg) $p -lt $mouseHWheelPos } 'Mouse Shift+Wheel left'

    Write-UiaLog "LONG_BOOKMARK_200_SCROLL_UIA_OK=True NAME_LEN=200 KB_RIGHT=$kbRightPos KB_CTRL_RIGHT=$kbCtrlRightPos KB_END=$kbEndPos KB_HOME=0 MOUSE_SHIFT_WHEEL=$mouseShiftRightPos MOUSE_HWHEEL=$mouseHWheelPos MOUSE_BACK=$mouseShiftBackPos"

    # --- Part 3: Chapter export via real Manage Bookmarks button + SaveFileDialog + ffprobe ---
    $btnCond4f = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
    $exportBtn4f = $null
    foreach ($b in $mgrBmEl4f.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond4f)) {
        if ($b.Current.Name -like '*Export*chapters*' -or $b.Current.Name -like '*Export*Chapters*') {
            $exportBtn4f = $b
            break
        }
    }
    if (-not $exportBtn4f -or -not $exportBtn4f.Current.IsEnabled) {
        throw "[S4f] Export Chapters button not found or disabled in Manage Bookmarks."
    }
    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWin4f.Hwnd)
    $exportBtn4f.SetFocus()
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> opens SaveFileDialog without holding a UIA InvokePattern call

    $saveDlgWin = $null
    $saveDlgDl = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $saveDlgDl) {
        $saveDlgWin = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4f2.Id) |
            Where-Object { $_.ClassName -eq '#32770' -and $_.Title -eq 'Export Bookmarks as Chapters' } |
            Select-Object -First 1
        if ($saveDlgWin) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $saveDlgWin) { throw "[S4f] 'Export Bookmarks as Chapters' SaveFileDialog did not open within 10s." }
    Start-Sleep -Milliseconds 350
    [void][UiaWin32Helper]::SetForegroundWindow($saveDlgWin.Hwnd)
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x53) # Alt+S -> Save
    $saveCloseDl = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $saveCloseDl) {
        if (-not [UiaWin32Helper]::IsWindowVisible($saveDlgWin.Hwnd)) { break }
        Start-Sleep -Milliseconds 100
    }
    if ([UiaWin32Helper]::IsWindowVisible($saveDlgWin.Hwnd)) {
        [void][UiaWin32Helper]::PostMessage($saveDlgWin.Hwnd, [UiaWin32Helper]::WM_COMMAND, [IntPtr][UiaWin32Helper]::IDOK, [UiaWin32Helper]::GetDlgItem($saveDlgWin.Hwnd, [UiaWin32Helper]::IDOK))
    }

    $exportedMkv = Join-Path $s4fMediaDir 'uia_multitrack_chapters.mkv'
    [void](Wait-StatusBarContains -MainEl $main4f2 -Substring 'Exported 2 bookmarks as chapters to uia_multitrack_chapters.mkv' -Context 'Chapter export')
    if (-not (Test-Path $exportedMkv) -or (Get-Item $exportedMkv).Length -le 0) {
        throw "[S4f] Expected non-empty exported chapter file at $exportedMkv."
    }

    [void][UiaWin32Helper]::SetForegroundWindow($mgrBmWin4f.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc -> close Manage Bookmarks
    Start-Sleep -Milliseconds 200
    Close-Cleanly -Proc $p4f2 -Hwnd $hwnd4f2

    $bmRowsJson = & $pythonCmd.Source -c "import json, sqlite3, sys; con = sqlite3.connect(sys.argv[1]); rows = con.execute('SELECT Name, PositionMs FROM Bookmarks ORDER BY PositionMs ASC, Id ASC').fetchall(); con.close(); print(json.dumps([{'name': r[0], 'pos_ms': r[1]} for r in rows]))" $s4fDb
    if ($LASTEXITCODE -ne 0) { throw "[S4f] Failed to query Bookmarks table for chapter comparison." }
    $savedBms4f = @($bmRowsJson | ConvertFrom-Json | ForEach-Object { $_ })
    if ($savedBms4f.Count -ne 2) { throw "[S4f] Expected 2 saved bookmarks in DB, got $($savedBms4f.Count)." }

    $probeJson = & $ffprobeCmd4f.Source -v error -show_chapters -of json $exportedMkv
    if ($LASTEXITCODE -ne 0) { throw "[S4f] ffprobe failed on $exportedMkv." }
    $probeObj = $probeJson | ConvertFrom-Json
    $chapters4f = @($probeObj.chapters)
    if ($chapters4f.Count -ne 2) {
        throw "[S4f] Expected 2 exported chapters in $exportedMkv, got $($chapters4f.Count)."
    }
    [double]$maxDeltaMs = 0.0
    for ($ci = 0; $ci -lt 2; $ci++) {
        $chTitle = [string]$chapters4f[$ci].tags.title
        $expTitle = [string]$savedBms4f[$ci].name
        if ($chTitle -cne $expTitle) {
            throw "[S4f] Chapter[$ci] title mismatch: expected len=$($expTitle.Length) '$expTitle', got len=$($chTitle.Length) '$chTitle'."
        }
        $chMs = [double]$chapters4f[$ci].start_time * 1000.0
        $expMs = [double]$savedBms4f[$ci].pos_ms
        $delta = [Math]::Abs($chMs - $expMs)
        if ($delta -gt $maxDeltaMs) { $maxDeltaMs = $delta }
        if ($delta -gt 2.0) {
            throw "[S4f] Chapter[$ci] start_time delta ${delta}ms exceeds 2ms (ch=$chMs, bm=$expMs)."
        }
    }
    $maxDeltaFmt = '{0:F3}' -f $maxDeltaMs
    Write-UiaLog "CHAPTER_EXPORT_UIA_OK=True CHAPTERS=2 OUTPUT=uia_multitrack_chapters.mkv MAX_TIME_DELTA_MS=$maxDeltaFmt"

    # --- Part 4: Corrupt-DB track-preference recovery on packaged/release exe ---
    $s4fCorruptProfile = Join-Path $workRoot 's_114_features_corrupt_profile'
    Copy-Item -Path $s4fProfile -Destination $s4fCorruptProfile -Recurse -Force
    $s4fCorruptLog = Join-Path (Join-Path $s4fCorruptProfile 'Logs') 'app.log'
    if (Test-Path -LiteralPath $s4fCorruptLog) { Remove-Item -LiteralPath $s4fCorruptLog -Force }
    $s4fCorruptDb = Join-Path $s4fCorruptProfile 'playlist.db'
    $s4fCorruptPy = @'
import json, sqlite3, sys
db_path = sys.argv[1]
con = sqlite3.connect(db_path)
try:
    con.execute("PRAGMA wal_checkpoint(TRUNCATE);")
    page_size = con.execute("PRAGMA page_size;").fetchone()[0]
    rows = con.execute("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;").fetchall()
    media_page = None
    other_pages = set()
    for name, rp in rows:
        if name.lower() == "mediafiles":
            media_page = int(rp)
        elif name.lower() in ("mediatrackpreferences", "bookmarks", "playbackpositions"):
            other_pages.add(int(rp))
    tp_rows = con.execute("SELECT AudioTrackName, SubtitleTrackName, AudioDelayMs, SubtitleDelayMs FROM MediaTrackPreferences;").fetchall()
finally:
    con.close()
if media_page is None or media_page <= 1 or media_page in other_pages:
    raise SystemExit(f"Invalid MediaFiles rootpage={media_page}, other={sorted(other_pages)}")
if len(tp_rows) != 1:
    raise SystemExit(f"Expected 1 MediaTrackPreferences row before corruption, got {len(tp_rows)}")
a_name, s_name, a_delay, s_delay = tp_rows[0]
if "french" not in (a_name or "").lower() or "spanish" not in (s_name or "").lower() or int(a_delay) != 100 or int(s_delay) != 50:
    raise SystemExit(f"Unexpected MediaTrackPreferences before corruption: {tp_rows[0]}")
with open(db_path, "r+b") as f:
    f.seek((media_page - 1) * page_size)
    f.write(b"\xff" * page_size)
    f.flush()
print(json.dumps({"page": media_page, "tp_count": len(tp_rows)}))
'@
    $s4fCorruptInfoJson = ($s4fCorruptPy | & $pythonCmd.Source - $s4fCorruptDb)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($s4fCorruptInfoJson)) {
        throw "[S4f] Failed to corrupt MediaFiles rootpage for track-preference recovery check (exit=$LASTEXITCODE)."
    }
    Write-UiaLog "[S4f] Corrupted MediaFiles rootpage in $s4fCorruptProfile ($s4fCorruptInfoJson)"

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4fCorruptProfile, 'Process')
    $p4fRec1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4fRec1)
    $hwnd4fRec1 = Wait-UntilReady -Proc $p4fRec1 -ProfileDir $s4fCorruptProfile -TimeoutSeconds 60 -MinReadyCount 1
    $main4fRec1 = Get-MainAutomationElement -Hwnd $hwnd4fRec1 -ProcessId $p4fRec1.Id
    $recNotice4f = Wait-StatusBarContains -MainEl $main4fRec1 -Substring 'recovered' -TimeoutMs 10000 -Context 'track-preference recovery notice'
    if ($recNotice4f.IndexOf('1 track preference', [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw "[S4f] Recovery notice '$recNotice4f' did not mention '1 track preference'."
    }
    $s4fCorruptBackups = @(Get-ChildItem -Path $s4fCorruptProfile -Filter 'playlist.db.corrupt.*' -ErrorAction SilentlyContinue)
    if ($s4fCorruptBackups.Count -lt 1) {
        throw "[S4f] Expected quarantined playlist.db.corrupt.* file in $s4fCorruptProfile."
    }
    Close-Cleanly -Proc $p4fRec1 -Hwnd $hwnd4fRec1

    $tpRecJson = & $pythonCmd.Source -c "import json, sqlite3, sys; con = sqlite3.connect(sys.argv[1]); rows = con.execute('SELECT AudioTrackName, SubtitleTrackName, AudioDelayMs, SubtitleDelayMs FROM MediaTrackPreferences').fetchall(); con.close(); print(json.dumps({'count': len(rows), 'audio': '' if not rows else rows[0][0], 'sub': '' if not rows else rows[0][1], 'adelay': 0 if not rows else rows[0][2], 'sdelay': 0 if not rows else rows[0][3]}))" $s4fCorruptDb
    if ($LASTEXITCODE -ne 0) { throw "[S4f] Failed to query rebuilt MediaTrackPreferences." }
    $tpRecObj = $tpRecJson | ConvertFrom-Json
    if (-not $tpRecObj -or [int]$tpRecObj.count -ne 1 -or $tpRecObj.audio -notlike '*French*' -or $tpRecObj.sub -notlike '*Spanish*' -or [int]$tpRecObj.adelay -ne 100 -or [int]$tpRecObj.sdelay -ne 50) {
        throw "[S4f] Unexpected rebuilt MediaTrackPreferences after recovery: $tpRecJson"
    }

    if (Test-Path -LiteralPath $s4fCorruptLog) { Remove-Item -LiteralPath $s4fCorruptLog -Force -ErrorAction SilentlyContinue }
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4fCorruptProfile, 'Process')
    $p4fRec2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$multiTrackVideo`"" -PassThru
    $spawnedProcs.Add($p4fRec2)
    $hwnd4fRec2 = Wait-UntilReady -Proc $p4fRec2 -ProfileDir $s4fCorruptProfile -TimeoutSeconds 60 -MinReadyCount 1
    $main4fRec2 = Get-MainAutomationElement -Hwnd $hwnd4fRec2 -ProcessId $p4fRec2.Id

    $recRestoreDl = [DateTime]::UtcNow.AddSeconds(15)
    $recDelaysOk = $false
    while ([DateTime]::UtcNow -lt $recRestoreDl) {
        $sbJoinedRec = (Get-StatusBarTexts -MainEl $main4fRec2) -join ' | '
        $t4fRec = Get-ElapsedSecondsFromUi -MainEl $main4fRec2
        if ($t4fRec -and $t4fRec.Elapsed -ge 1 -and $sbJoinedRec -like '*Sub +50 ms*' -and $sbJoinedRec -like '*Audio +100 ms*') {
            $recDelaysOk = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $recDelaysOk) {
        $sbNowRec = (Get-StatusBarTexts -MainEl $main4fRec2) -join ' | '
        throw "[S4f] Recovered delays were not restored on relaunch (saw: $sbNowRec)."
    }

    $audioSubRec = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4fRec2 -PidVal $p4fRec2.Id -MainEl $main4fRec2 -SubmenuName 'Audio Track'
    $frRecIdx = -1
    for ($i = 0; $i -lt $audioSubRec.Names.Count; $i++) {
        if ($audioSubRec.Names[$i] -like '*French*') { $frRecIdx = $i }
    }
    if ($frRecIdx -lt 0) { throw "[S4f] French audio track missing after recovery: $($audioSubRec.Names -join ', ')" }
    $frRecChecked = Test-MenuItemChecked -ItemEl $audioSubRec.Elements[$frRecIdx]
    [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 80; [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 120
    if ($frRecChecked -ne $true) {
        throw "[S4f] Expected French audio track checked after recovery (got $frRecChecked)."
    }

    $subSubRec = Open-NamedPlaybackSubmenuByKeyboard -Hwnd $hwnd4fRec2 -PidVal $p4fRec2.Id -MainEl $main4fRec2 -SubmenuName 'Subtitles'
    $spRecIdx = -1
    for ($i = 0; $i -lt $subSubRec.Names.Count; $i++) {
        if ($subSubRec.Names[$i] -like '*Spanish*') { $spRecIdx = $i }
    }
    if ($spRecIdx -lt 0) { throw "[S4f] Spanish subtitle track missing after recovery: $($subSubRec.Names -join ', ')" }
    $spRecChecked = Test-MenuItemChecked -ItemEl $subSubRec.Elements[$spRecIdx]
    [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 80; [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 120
    if ($spRecChecked -ne $true) {
        throw "[S4f] Expected Spanish subtitle track checked after recovery (got $spRecChecked)."
    }
    Close-Cleanly -Proc $p4fRec2 -Hwnd $hwnd4fRec2
    Write-UiaLog "TRACK_PREFS_RECOVERY_UIA_OK=True AUDIO=French SUB=Spanish AUDIO_DELAY_MS=100 SUB_DELAY_MS=50 QUARANTINED=$($s4fCorruptBackups.Count)"
    } # session 4f

    if (Test-SessionSelected '4l') {
    # ================================================================
    # Session 4l: Import 10 chapters as bookmarks (<= 1 ms, deduped)
    # ================================================================
    $ffprobeCmd4l = Get-Command ffprobe -ErrorAction SilentlyContinue
    if (-not $ffprobeCmd4l) {
        throw "[S4l] ffprobe.exe was not found on PATH; cannot verify imported chapters."
    }

    Write-UiaLog "[S4l] Generating 20s 10-chapter MKV clip..."
    $s4lProfile = Join-Path $workRoot 's_116_chap_import_profile'
    $s4lMediaDir = Join-Path $workRoot 's_116_chap_import_media'
    New-Item -ItemType Directory -Force -Path $s4lProfile, $s4lMediaDir | Out-Null
    $s4lMeta = Join-Path $s4lMediaDir 'ten_chapters.ffmeta'
    $s4lMkv = Join-Path $s4lMediaDir 'ten_chapters.mkv'
    $s4lSpec = @(
        @{ Start = 0;     End = 1250;  Title = 'Overture' },
        @{ Start = 1250;  End = 3417;  Title = 'Scene 1: Arrival' },
        @{ Start = 3417;  End = 5803;  Title = 'Cafe Dialogue - Morning' },
        @{ Start = 5803;  End = 7125;  Title = 'Act II Opening' },
        @{ Start = 7125;  End = 9640;  Title = 'Chase Sequence' },
        @{ Start = 9640;  End = 11008; Title = 'Quiet Interlude' },
        @{ Start = 11008; End = 13555; Title = 'Turning Point' },
        @{ Start = 13555; End = 16290; Title = 'Epilogue Preview' },
        @{ Start = 16290; End = 18742; Title = 'Credits Roll' },
        @{ Start = 18742; End = 20000; Title = 'Post-Credits Tag' }
    )
    $metaSb4l = New-Object System.Text.StringBuilder
    [void]$metaSb4l.Append(";FFMETADATA1`n")
    foreach ($c4 in $s4lSpec) {
        [void]$metaSb4l.Append("[CHAPTER]`nTIMEBASE=1/1000`nSTART=$($c4.Start)`nEND=$($c4.End)`ntitle=$($c4.Title)`n")
    }
    [System.IO.File]::WriteAllText($s4lMeta, $metaSb4l.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'color=c=black:s=160x120:r=5:d=20' -f ffmetadata -i $s4lMeta -map 0:v -map_metadata 1 -c:v libx264 -preset ultrafast -pix_fmt yuv420p $s4lMkv
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4lMkv)) {
        throw "[S4l] ffmpeg failed to generate 10-chapter MKV clip."
    }

    $probeJson4l = & $ffprobeCmd4l.Source -v error -show_chapters -of json $s4lMkv
    if ($LASTEXITCODE -ne 0) { throw "[S4l] ffprobe failed on $s4lMkv." }
    $probeChapters4l = @((($probeJson4l | ConvertFrom-Json).chapters) | Sort-Object { [double]$_.start_time })
    if ($probeChapters4l.Count -ne 10) {
        throw "[S4l] Expected 10 chapters from ffprobe, got $($probeChapters4l.Count)."
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4lProfile, 'Process')
    $p4l = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4lMkv`"" -PassThru
    $spawnedProcs.Add($p4l)
    $hwnd4l = Wait-UntilReady -Proc $p4l -ProfileDir $s4lProfile -TimeoutSeconds 60 -MinReadyCount 1
    $main4l = Get-MainAutomationElement -Hwnd $hwnd4l -ProcessId $p4l.Id
    $stopBtn4l = $null
    $stopDl4l = [DateTime]::UtcNow.AddSeconds(15)
    $stopCond4l = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')
    while ([DateTime]::UtcNow -lt $stopDl4l) {
        $stopBtn4l = $main4l.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $stopCond4l)
        if ($stopBtn4l) { break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $stopBtn4l) { throw "[S4l] Could not find 'Stop' button within 15s." }
    Start-Sleep -Milliseconds 600

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4l)
    $stopBtn4l.SetFocus()
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendCtrlShiftKey(0x42) # Ctrl+Shift+B -> Manage Bookmarks
    $mgrWin4l = $null
    $mgrDl4l = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $mgrDl4l) {
        $mgrWin4l = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4l.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4l -and $_.Title -like '*Bookmarks*' } |
            Select-Object -First 1
        if ($mgrWin4l) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $mgrWin4l) { throw "[S4l] Ctrl+Shift+B did not open 'Manage Bookmarks' dialog within 8s." }
    $mgrEl4l = [System.Windows.Automation.AutomationElement]::FromHandle($mgrWin4l.Hwnd)

    $importBtnCond4l = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Import chapters as bookmarks'))
    )
    $importBtn4l = $mgrEl4l.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $importBtnCond4l)
    if (-not $importBtn4l) { throw "[S4l] Could not find 'Import chapters as bookmarks' button." }

    $importInvoke4l = $importBtn4l.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $statusCond4l = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Bookmarks status')
    $listItemCond4l = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)

    # First import: must add 10 bookmarks.
    $importInvoke4l.Invoke()
    $stDl4l = [DateTime]::UtcNow.AddSeconds(10)
    $stText1 = ''
    $ok1 = $false
    while ([DateTime]::UtcNow -lt $stDl4l) {
        try {
            $sn = $mgrEl4l.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $statusCond4l)
            if ($sn) {
                $sh = [IntPtr]$sn.Current.NativeWindowHandle
                if ($sh -ne [IntPtr]::Zero) { $stText1 = [UiaWin32Helper]::GetControlText($sh).Trim() }
            }
            $items1 = $mgrEl4l.FindAll([System.Windows.Automation.TreeScope]::Descendants, $listItemCond4l)
            if ($stText1 -like '*Imported 10 chapters as bookmarks*' -and $items1.Count -eq 10) {
                $ok1 = $true
                break
            }
        }
        catch { }
        Start-Sleep -Milliseconds 120
    }
    if (-not $ok1) { throw "[S4l] First chapter import did not add 10 bookmarks (status='$stText1')." }

    # Second import: must add 0 duplicates.
    $importBtn4l = $mgrEl4l.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $importBtnCond4l)
    $importBtn4l.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $stDl4l2 = [DateTime]::UtcNow.AddSeconds(10)
    $stText2 = ''
    $ok2 = $false
    while ([DateTime]::UtcNow -lt $stDl4l2) {
        try {
            $sn = $mgrEl4l.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $statusCond4l)
            if ($sn) {
                $sh = [IntPtr]$sn.Current.NativeWindowHandle
                if ($sh -ne [IntPtr]::Zero) { $stText2 = [UiaWin32Helper]::GetControlText($sh).Trim() }
            }
            $items2 = $mgrEl4l.FindAll([System.Windows.Automation.TreeScope]::Descendants, $listItemCond4l)
            if ($stText2 -like '*All 10 chapters are already saved as bookmarks*' -and $items2.Count -eq 10) {
                $ok2 = $true
                break
            }
        }
        catch { }
        Start-Sleep -Milliseconds 120
    }
    if (-not $ok2) { throw "[S4l] Second chapter import did not skip all 10 duplicates (status='$stText2')." }

    [void][UiaWin32Helper]::SetForegroundWindow($mgrWin4l.Hwnd)
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    Start-Sleep -Milliseconds 200
    Close-Cleanly -Proc $p4l -Hwnd $hwnd4l

    $s4lDb = Join-Path $s4lProfile 'playlist.db'
    $bmJson4l = & $pythonCmd.Source -c "import json, sqlite3, sys; con = sqlite3.connect(sys.argv[1]); rows = con.execute('SELECT Name, PositionMs FROM Bookmarks ORDER BY PositionMs ASC, Id ASC').fetchall(); con.close(); print(json.dumps([{'name': r[0], 'pos_ms': r[1]} for r in rows]))" $s4lDb
    if ($LASTEXITCODE -ne 0) { throw "[S4l] Failed to query Bookmarks table." }
    $savedBms4l = @($bmJson4l | ConvertFrom-Json | ForEach-Object { $_ })
    if ($savedBms4l.Count -ne 10) {
        throw "[S4l] Expected 10 bookmarks in DB after two imports, got $($savedBms4l.Count)."
    }

    [double]$maxDelta4l = 0.0
    for ($ci = 0; $ci -lt 10; $ci++) {
        $expTitle = [string]$probeChapters4l[$ci].tags.title
        $actTitle = [string]$savedBms4l[$ci].name
        if ($actTitle -cne $expTitle) {
            throw "[S4l] Chapter[$ci] title mismatch: expected '$expTitle', got '$actTitle'."
        }
        $expMs = [double]$probeChapters4l[$ci].start_time * 1000.0
        $actMs = [double]$savedBms4l[$ci].pos_ms
        $delta = [Math]::Abs($actMs - $expMs)
        if ($delta -gt $maxDelta4l) { $maxDelta4l = $delta }
        if ($delta -gt 1.0) {
            throw "[S4l] Chapter[$ci] start delta ${delta}ms exceeds 1ms (bm=$actMs, ffprobe=$expMs)."
        }
    }
    $maxDelta4lFmt = '{0:F3}' -f $maxDelta4l
    Write-UiaLog "CHAPTER_IMPORT_UIA_OK=True CHAPTERS=10 SECOND_IMPORT_ADDED=0 MAX_TIME_DELTA_MS=$maxDelta4lFmt"
    } # session 4l

    if (Test-SessionSelected '4m') {
    # ================================================================
    # Session 4m: Preferred audio & subtitle languages (unopened vs manual)
    # ================================================================
    Write-UiaLog "[S4m] Generating two multi-track MKV clips (eng+fra audio, eng+spa subs)..."
    $s4mProfile = Join-Path $workRoot 's_116_pref_lang_profile'
    $s4mMediaDir = Join-Path $workRoot 's_116_pref_lang_media'
    New-Item -ItemType Directory -Force -Path $s4mProfile, $s4mMediaDir | Out-Null
    $s4mSubEng = Join-Path $s4mMediaDir 'eng.srt'
    $s4mSubSpa = Join-Path $s4mMediaDir 'spa.srt'
    $utf8NoBom4m = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($s4mSubEng, "1`n00:00:00,000 --> 00:01:00,000`nEnglish line`n", $utf8NoBom4m)
    [System.IO.File]::WriteAllText($s4mSubSpa, "1`n00:00:00,000 --> 00:01:00,000`nLinea espanola`n", $utf8NoBom4m)
    $s4mNewClip = Join-Path $s4mMediaDir 'pref_new.mkv'
    $s4mOtherClip = Join-Path $s4mMediaDir 'pref_other.mkv'
    $s4mNoRememberClip = Join-Path $s4mMediaDir 'pref_no_remember.mkv'

    # Long enough that no session, which goes on where the last one stopped, reaches the end.
    foreach ($outMkv in @($s4mNewClip, $s4mOtherClip, $s4mNoRememberClip)) {
        & $ffmpegCmd.Source -y -hide_banner -loglevel error `
            -f lavfi -i 'color=c=black:s=160x120:r=5:d=60' `
            -f lavfi -i 'sine=frequency=440:duration=60' `
            -f lavfi -i 'sine=frequency=660:duration=60' `
            -i $s4mSubEng -i $s4mSubSpa `
            -map 0:v -map 1:a -map 2:a -map 3:s -map 4:s `
            -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 5 `
            -c:a aac -c:s subrip `
            -metadata:s:a:0 language=eng -metadata:s:a:0 title=English `
            -metadata:s:a:1 language=fra -metadata:s:a:1 title=French `
            -metadata:s:s:0 language=eng -metadata:s:s:0 title=English `
            -metadata:s:s:1 language=spa -metadata:s:s:1 title=Spanish `
            $outMkv
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $outMkv)) {
            throw "[S4m] ffmpeg failed to generate $outMkv."
        }
    }

    function Open-SubmenuByKeyboard4m {
        param([IntPtr]$Hwnd, [int]$PidVal, [object]$ParentPopup, [string]$ItemName, [System.Collections.Generic.HashSet[IntPtr]]$ExcludeHwnds)
        $idx = $ParentPopup.Names.IndexOf($ItemName)
        if ($idx -lt 0) { throw "[S4m] '$ItemName' not found in popup ($($ParentPopup.Names -join ', '))." }
        for ($k = 0; $k -lt 40; $k++) {
            if ($ParentPopup.Elements[$idx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 45
        }
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x27) # VK_RIGHT
        $dl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $dl) {
            $pop = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $ExcludeHwnds) | Select-Object -First 1
            if ($pop -and $pop.Elements.Count -gt 0) { return $pop }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4m] Right arrow on '$ItemName' did not open its submenu."
    }

    function Open-PlaybackMenu4m {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$RequiredItem)
        $stopEl = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Stop')))
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        if ($stopEl) { try { $stopEl.SetFocus() } catch { } }
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> Playback
        $dl = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $dl) {
            $pop = @(Get-PopupMenuItems -MainHwnd $Hwnd -ProcessId $PidVal -ExcludeHwnds $null) |
                Where-Object { $_.Names -contains $RequiredItem } | Select-Object -First 1
            if ($pop) { return $pop }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4m] Alt+P did not open Playback dropdown containing '$RequiredItem'."
    }

    function Select-PlaybackSubmenuItem4m {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$Sub1, [string]$Sub2, [string]$ItemName)
        $pb = Open-PlaybackMenu4m -Hwnd $Hwnd -PidVal $PidVal -MainEl $MainEl -RequiredItem $Sub1
        $excl = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$excl.Add($pb.Hwnd)
        $s1 = Open-SubmenuByKeyboard4m -Hwnd $Hwnd -PidVal $PidVal -ParentPopup $pb -ItemName $Sub1 -ExcludeHwnds $excl
        [void]$excl.Add($s1.Hwnd)
        $s2 = Open-SubmenuByKeyboard4m -Hwnd $Hwnd -PidVal $PidVal -ParentPopup $s1 -ItemName $Sub2 -ExcludeHwnds $excl
        $hitIdx = $s2.Names.IndexOf($ItemName)
        if ($hitIdx -lt 0) { throw "[S4m] '$ItemName' not found in '$Sub2' ($($s2.Names -join ', '))." }
        for ($k = 0; $k -lt 40; $k++) {
            if ($s2.Elements[$hitIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 45
        }
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        Start-Sleep -Milliseconds 180
    }

    function Read-CheckedTrackName4m {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$SubName)
        $pb = Open-PlaybackMenu4m -Hwnd $Hwnd -PidVal $PidVal -MainEl $MainEl -RequiredItem $SubName
        $excl = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$excl.Add($pb.Hwnd)
        $subPopup = Open-SubmenuByKeyboard4m -Hwnd $Hwnd -PidVal $PidVal -ParentPopup $pb -ItemName $SubName -ExcludeHwnds $excl
        $checked = ''
        for ($i = 0; $i -lt $subPopup.Elements.Count; $i++) {
            $el = $subPopup.Elements[$i]
            try {
                $tObj = $null
                if ($el.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tObj)) {
                    if (([System.Windows.Automation.TogglePattern]$tObj).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) {
                        $checked = [string]$el.Current.Name
                        break
                    }
                }
            }
            catch { }
            try {
                $isChecked = $el.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::ItemStatusProperty)
                if ([string]$isChecked -like '*Checked*') { $checked = [string]$el.Current.Name; break }
            }
            catch { }
        }
        [void][UiaWin32Helper]::SetForegroundWindow($Hwnd)
        [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendKey(0x1B); Start-Sleep -Milliseconds 60
        return $checked
    }

    function Select-TrackDirect4m {
        param([IntPtr]$Hwnd, [int]$PidVal, [System.Windows.Automation.AutomationElement]$MainEl, [string]$SubName, [string]$MatchSub)
        $pb = Open-PlaybackMenu4m -Hwnd $Hwnd -PidVal $PidVal -MainEl $MainEl -RequiredItem $SubName
        $excl = New-Object 'System.Collections.Generic.HashSet[IntPtr]'
        [void]$excl.Add($pb.Hwnd)
        $subPopup = Open-SubmenuByKeyboard4m -Hwnd $Hwnd -PidVal $PidVal -ParentPopup $pb -ItemName $SubName -ExcludeHwnds $excl
        $hitIdx = -1
        for ($i = 0; $i -lt $subPopup.Names.Count; $i++) {
            if ($subPopup.Names[$i] -like "*$MatchSub*") { $hitIdx = $i; break }
        }
        if ($hitIdx -lt 0) { throw "[S4m] Track matching '$MatchSub' not found in '$SubName' ($($subPopup.Names -join ', '))." }
        for ($k = 0; $k -lt 40; $k++) {
            if ($subPopup.Elements[$hitIdx].Current.HasKeyboardFocus) { break }
            [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
            Start-Sleep -Milliseconds 45
        }
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        Start-Sleep -Milliseconds 200
    }

    # 1) Configure preferred languages via UI menu and verify settings.json persistence.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4m1)
    $hwnd4m1 = Wait-UntilReady -Proc $p4m1 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 1
    $main4m1 = Get-MainAutomationElement -Hwnd $hwnd4m1 -ProcessId $p4m1.Id
    Select-PlaybackSubmenuItem4m -Hwnd $hwnd4m1 -PidVal $p4m1.Id -MainEl $main4m1 -Sub1 'Audio Track' -Sub2 'Preferred Audio Language' -ItemName 'French'
    [void](Wait-StatusBarContains -MainEl $main4m1 -Substring 'Preferred audio language: French' -Context 'S4m pref audio')
    Select-PlaybackSubmenuItem4m -Hwnd $hwnd4m1 -PidVal $p4m1.Id -MainEl $main4m1 -Sub1 'Subtitles' -Sub2 'Preferred Subtitle Language' -ItemName 'Spanish'
    [void](Wait-StatusBarContains -MainEl $main4m1 -Substring 'Preferred subtitle language: Spanish' -Context 'S4m pref sub')
    Close-Cleanly -Proc $p4m1 -Hwnd $hwnd4m1

    $s4mSettings = Get-Content (Join-Path $s4mProfile 'settings.json') -Raw | ConvertFrom-Json
    if ($s4mSettings.PreferredAudioLanguage -ne 'fr' -or $s4mSettings.PreferredSubtitleLanguage -ne 'es') {
        throw "[S4m] Expected settings.json PreferredAudioLanguage='fr' and PreferredSubtitleLanguage='es', got audio='$($s4mSettings.PreferredAudioLanguage)' sub='$($s4mSettings.PreferredSubtitleLanguage)'."
    }

    # 2) Open pref_new.mkv (never opened before) -> must start on French audio & Spanish subtitles.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4mNewClip`"" -PassThru
    $spawnedProcs.Add($p4m2)
    $hwnd4m2 = Wait-UntilReady -Proc $p4m2 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 2
    $main4m2 = Get-MainAutomationElement -Hwnd $hwnd4m2 -ProcessId $p4m2.Id
    Start-Sleep -Milliseconds 1200
    $newAudio = Read-CheckedTrackName4m -Hwnd $hwnd4m2 -PidVal $p4m2.Id -MainEl $main4m2 -SubName 'Audio Track'
    $newSub = Read-CheckedTrackName4m -Hwnd $hwnd4m2 -PidVal $p4m2.Id -MainEl $main4m2 -SubName 'Subtitles'
    if ($newAudio -notlike '*French*' -or $newSub -notlike '*Spanish*') {
        throw "[S4m] Unopened pref_new.mkv expected French/Spanish, got audio='$newAudio' sub='$newSub'."
    }
    # Hand-pick English audio & English subtitles on pref_new.mkv.
    Select-TrackDirect4m -Hwnd $hwnd4m2 -PidVal $p4m2.Id -MainEl $main4m2 -SubName 'Audio Track' -MatchSub 'English'
    Select-TrackDirect4m -Hwnd $hwnd4m2 -PidVal $p4m2.Id -MainEl $main4m2 -SubName 'Subtitles' -MatchSub 'English'
    Close-Cleanly -Proc $p4m2 -Hwnd $hwnd4m2

    # 3) Reopen pref_new.mkv -> hand-picked English tracks must WIN.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m3 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4mNewClip`"" -PassThru
    $spawnedProcs.Add($p4m3)
    $hwnd4m3 = Wait-UntilReady -Proc $p4m3 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 3
    $main4m3 = Get-MainAutomationElement -Hwnd $hwnd4m3 -ProcessId $p4m3.Id
    Start-Sleep -Milliseconds 1200
    $winAudio = Read-CheckedTrackName4m -Hwnd $hwnd4m3 -PidVal $p4m3.Id -MainEl $main4m3 -SubName 'Audio Track'
    $winSub = Read-CheckedTrackName4m -Hwnd $hwnd4m3 -PidVal $p4m3.Id -MainEl $main4m3 -SubName 'Subtitles'
    if ($winAudio -notlike '*English*' -or $winSub -notlike '*English*') {
        throw "[S4m] Reopened pref_new.mkv expected manual English/English to win, got audio='$winAudio' sub='$winSub'."
    }
    Close-Cleanly -Proc $p4m3 -Hwnd $hwnd4m3

    # 4) Open pref_other.mkv (never opened before) -> still gets French/Spanish.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m4 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4mOtherClip`"" -PassThru
    $spawnedProcs.Add($p4m4)
    $hwnd4m4 = Wait-UntilReady -Proc $p4m4 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 4
    $main4m4 = Get-MainAutomationElement -Hwnd $hwnd4m4 -ProcessId $p4m4.Id
    Start-Sleep -Milliseconds 1200
    $otherAudio = Read-CheckedTrackName4m -Hwnd $hwnd4m4 -PidVal $p4m4.Id -MainEl $main4m4 -SubName 'Audio Track'
    $otherSub = Read-CheckedTrackName4m -Hwnd $hwnd4m4 -PidVal $p4m4.Id -MainEl $main4m4 -SubName 'Subtitles'
    if ($otherAudio -notlike '*French*' -or $otherSub -notlike '*Spanish*') {
        throw "[S4m] Unopened pref_other.mkv expected French/Spanish, got audio='$otherAudio' sub='$otherSub'."
    }
    Close-Cleanly -Proc $p4m4 -Hwnd $hwnd4m4

    # 5) Turn off Remember Track Preferences and reset preferred languages; hand-pick non-default tracks, restart, and verify defaults return.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m5 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4mNoRememberClip`"" -PassThru
    $spawnedProcs.Add($p4m5)
    $hwnd4m5 = Wait-UntilReady -Proc $p4m5 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 5
    $main4m5 = Get-MainAutomationElement -Hwnd $hwnd4m5 -ProcessId $p4m5.Id
    Select-PlaybackSubmenuItem4m -Hwnd $hwnd4m5 -PidVal $p4m5.Id -MainEl $main4m5 -Sub1 'Audio Track' -Sub2 'Preferred Audio Language' -ItemName 'Default (media)'
    [void](Wait-StatusBarContains -MainEl $main4m5 -Substring 'Preferred audio language reset to media default' -Context 'S4m reset audio lang')
    Select-PlaybackSubmenuItem4m -Hwnd $hwnd4m5 -PidVal $p4m5.Id -MainEl $main4m5 -Sub1 'Subtitles' -Sub2 'Preferred Subtitle Language' -ItemName 'Default (media)'
    [void](Wait-StatusBarContains -MainEl $main4m5 -Substring 'Preferred subtitle language reset to media default' -Context 'S4m reset sub lang')
    $pbToggle = Open-PlaybackMenu4m -Hwnd $hwnd4m5 -PidVal $p4m5.Id -MainEl $main4m5 -RequiredItem 'Remember Track Preferences'
    $remIdx = $pbToggle.Names.IndexOf('Remember Track Preferences')
    if ($remIdx -lt 0) { throw "[S4m] 'Remember Track Preferences' menu item not found." }
    for ($k = 0; $k -lt 40; $k++) {
        if ($pbToggle.Elements[$remIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28)
        Start-Sleep -Milliseconds 45
    }
    Start-Sleep -Milliseconds 60
    [UiaWin32Helper]::SendKey(0x0D)
    [void](Wait-StatusBarContains -MainEl $main4m5 -Substring 'Remember track preferences: Off' -Context 'S4m remember off')
    Select-TrackDirect4m -Hwnd $hwnd4m5 -PidVal $p4m5.Id -MainEl $main4m5 -SubName 'Audio Track' -MatchSub 'French'
    Select-TrackDirect4m -Hwnd $hwnd4m5 -PidVal $p4m5.Id -MainEl $main4m5 -SubName 'Subtitles' -MatchSub 'Spanish'
    Close-Cleanly -Proc $p4m5 -Hwnd $hwnd4m5

    $s4mSettingsOff = Get-Content (Join-Path $s4mProfile 'settings.json') -Raw | ConvertFrom-Json
    if ($s4mSettingsOff.RememberTrackPreferences -ne $false) {
        throw "[S4m] Expected settings.json RememberTrackPreferences=false, got '$($s4mSettingsOff.RememberTrackPreferences)'."
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4mProfile, 'Process')
    $p4m6 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4mNoRememberClip`"" -PassThru
    $spawnedProcs.Add($p4m6)
    $hwnd4m6 = Wait-UntilReady -Proc $p4m6 -ProfileDir $s4mProfile -TimeoutSeconds 60 -MinReadyCount 6
    $main4m6 = Get-MainAutomationElement -Hwnd $hwnd4m6 -ProcessId $p4m6.Id
    Start-Sleep -Milliseconds 1200
    $defAudio = Read-CheckedTrackName4m -Hwnd $hwnd4m6 -PidVal $p4m6.Id -MainEl $main4m6 -SubName 'Audio Track'
    $defSub = Read-CheckedTrackName4m -Hwnd $hwnd4m6 -PidVal $p4m6.Id -MainEl $main4m6 -SubName 'Subtitles'
    if ($defAudio -notlike '*English*' -or $defSub -like '*Spanish*') {
        throw "[S4m] With Remember Track Preferences off, expected default English audio and non-Spanish sub after restart, got audio='$defAudio' sub='$defSub'."
    }
    Close-Cleanly -Proc $p4m6 -Hwnd $hwnd4m6

    Write-UiaLog "PREFERRED_LANGUAGES_UIA_OK=True NEW_FILE_AUDIO=French NEW_FILE_SUB=Spanish MANUAL_WIN_AUDIO=English MANUAL_WIN_SUB=English REMEMBER_SWITCH_OFF_DEFAULT_OK=True"    } # session 4m

    if (Test-SessionSelected '4i') {
    # ================================================================
    # Session 4i: Damaged playlist.db recovers playlist entries in exact
    # non-alphabetical order with the recovered count in the notice
    # ================================================================
    Write-UiaLog "Starting Session 4i (Damaged playlist.db file-list recovery)..."
    $s4iMediaDir = Join-Path $workRoot 's_115_rec_media'
    $s4iSeedProfile = Join-Path $workRoot 's_115_rec_seed'
    $s4iHdrProfile = Join-Path $workRoot 's_115_rec_hdr'
    $s4iLeafProfile = Join-Path $workRoot 's_115_rec_leaf'
    New-Item -ItemType Directory -Force -Path $s4iMediaDir, $s4iSeedProfile, $s4iHdrProfile, $s4iLeafProfile | Out-Null

    $s4iBaseClip = Join-Path $s4iMediaDir '_template.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=128x96:rate=5:duration=2' -c:v libx264 -preset ultrafast -pix_fmt yuv420p $s4iBaseClip
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4iBaseClip)) {
        throw "[S4i] Failed to generate synthetic template clip via ffmpeg."
    }

    $s4iOrderedNames = New-Object System.Collections.Generic.List[string]
    $s4iOrderedPaths = New-Object System.Collections.Generic.List[string]
    for ($k = 0; $k -lt 120; $k++) {
        $perm = (($k * 37) + 13) % 120
        $fn = 'clip_{0:D3}_seq_{1:D3}.mp4' -f $perm, $k
        $fp = Join-Path $s4iMediaDir $fn
        Copy-Item -LiteralPath $s4iBaseClip -Destination $fp -Force
        $s4iOrderedNames.Add($fn)
        $s4iOrderedPaths.Add($fp)
    }
    Remove-Item -LiteralPath $s4iBaseClip -Force -ErrorAction SilentlyContinue

    $s4iNeutralSettings = '{"SettingsVersion":"11","PlayOnAdd":false,"ResumePlayback":false}'
    $utf8NoBom4i = New-Object System.Text.UTF8Encoding($false)
    foreach ($prof in @($s4iSeedProfile, $s4iHdrProfile, $s4iLeafProfile)) {
        [System.IO.File]::WriteAllText((Join-Path $prof 'settings.json'), $s4iNeutralSettings, $utf8NoBom4i)
    }

    # Launch once on clean seed profile to create genuine current-schema playlist.db.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4iSeedProfile, 'Process')
    $pS4iSeed = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($pS4iSeed)
    $hwndS4iSeed = Wait-UntilReady -Proc $pS4iSeed -ProfileDir $s4iSeedProfile -TimeoutSeconds 60
    Close-Cleanly -Proc $pS4iSeed -Hwnd $hwndS4iSeed

    $s4iSeedDb = Join-Path $s4iSeedProfile 'playlist.db'
    $s4iManifestPath = Join-Path $workRoot 's4i_manifest.json'
    [System.IO.File]::WriteAllText($s4iManifestPath, ($s4iOrderedPaths | ConvertTo-Json -Compress), $utf8NoBom4i)

    $s4iPy = @'
import json, os, sqlite3, sys
action = sys.argv[1]
db_path = sys.argv[2]
manifest_path = sys.argv[3]
paths = json.load(open(manifest_path, 'r', encoding='utf-8'))

def checkpoint(p):
    con = sqlite3.connect(p)
    try:
        con.execute('PRAGMA wal_checkpoint(TRUNCATE);')
    finally:
        con.close()

if action == 'seed':
    con = sqlite3.connect(db_path)
    try:
        con.execute('PRAGMA journal_mode=WAL;')
        for i, fp in enumerate(paths):
            fn = os.path.basename(fp)
            d = os.path.dirname(fp)
            meta = json.dumps({'idx': str(i), 'pad': 'M' * 200})
            con.execute(
                'INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (?,?,?,?,?,?,?,?,1);',
                (fp, fn, d, 2000, '2026-12-23T01:00:00.0000000Z', '', '', meta))
        con.execute('INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (1, ?, "First Bm", 500, "2026-12-23T01:00:00.0000000Z", "");', (paths[0],))
        con.execute('INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (2, ?, "Second Bm", 1500, "2026-12-23T01:01:00.0000000Z", "");', (paths[0],))
        con.execute('INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (?, 1200, 2000, "2026-12-23T01:02:00.0000000Z", "");', (paths[0],))
        con.commit()
    finally:
        con.close()
    checkpoint(db_path)
    print('SEED_OK')
elif action == 'corrupt_header':
    with open(db_path, 'r+b') as f:
        f.seek(0)
        f.write(b'CORRUPT_HEADER!!')
    print('HDR_CORRUPTED')
elif action == 'corrupt_mid_leaf':
    con = sqlite3.connect(db_path)
    try:
        ps = int(con.execute('PRAGMA page_size;').fetchone()[0])
        roots = {int(r[0]) for r in con.execute('SELECT rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;').fetchall()}
    finally:
        con.close()
    checkpoint(db_path)
    raw = open(db_path, 'rb').read()
    page_count = len(raw) // ps
    target_marker = os.path.basename(paths[60]).encode('ascii')
    matched_page = -1
    for p in range(2, page_count + 1):
        if p in roots:
            continue
        start = (p - 1) * ps
        if raw[start] != 0x0D:
            continue
        if target_marker in raw[start:start + ps]:
            matched_page = p
            break
    if matched_page <= 1:
        raise RuntimeError(f'Could not find leaf page containing {target_marker!r}')
    wiped = raw[(matched_page - 1) * ps : matched_page * ps]
    surviving = [os.path.basename(fp) for fp in paths if os.path.basename(fp).encode('ascii') not in wiped]
    with open(db_path, 'r+b') as f:
        f.seek((matched_page - 1) * ps)
        f.write(b'\xff' * ps)
    print(json.dumps({'wiped_page': matched_page, 'surviving': surviving}))
elif action == 'read_state':
    con = sqlite3.connect(db_path)
    try:
        files = [r[0] for r in con.execute('SELECT Filename FROM MediaFiles WHERE InPlaylist = 1 ORDER BY rowid ASC;').fetchall()]
        bms = int(con.execute('SELECT COUNT(*) FROM Bookmarks;').fetchone()[0])
        pos = int(con.execute('SELECT COUNT(*) FROM PlaybackPositions;').fetchone()[0])
    finally:
        con.close()
    print(json.dumps({'files': files, 'bookmarks': bms, 'positions': pos}))
'@
    $s4iSeedOut = ($s4iPy | & $pythonCmd.Source - seed $s4iSeedDb $s4iManifestPath)
    if ($LASTEXITCODE -ne 0) { throw "[S4i] Failed to seed playlist.db (exit=$LASTEXITCODE)." }

    $getS4iPlaylistItems = {
        param($PlEl)
        $cond = New-Object System.Windows.Automation.OrCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
        $raw = $PlEl.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
        $list = New-Object System.Collections.Generic.List[string]
        for ($idx = 0; $idx -lt $raw.Count; $idx++) {
            $list.Add([string]$raw.Item($idx).Current.Name)
        }
        return ,$list
    }

    # Sub-case A: Header damage -> all 120 entries in exact non-alphabetical order + counts in notice.
    $s4iHdrDb = Join-Path $s4iHdrProfile 'playlist.db'
    Copy-Item -LiteralPath $s4iSeedDb -Destination $s4iHdrDb -Force
    $null = ($s4iPy | & $pythonCmd.Source - corrupt_header $s4iHdrDb $s4iManifestPath)
    if ($LASTEXITCODE -ne 0) { throw "[S4i-A] Failed to corrupt header." }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4iHdrProfile, 'Process')
    $pS4iA = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($pS4iA)
    $hwndS4iA = Wait-UntilReady -Proc $pS4iA -ProfileDir $s4iHdrProfile -TimeoutSeconds 60
    $mainS4iA = Get-MainAutomationElement -Hwnd $hwndS4iA -ProcessId $pS4iA.Id

    if ((Get-ChildItem -LiteralPath $s4iHdrProfile -Filter 'playlist.db*.corrupt.*' -ErrorAction SilentlyContinue).Count -eq 0) {
        throw "[S4i-A] Expected quarantined playlist.db.corrupt.* copy."
    }
    [void](Wait-StatusBarContains -MainEl $mainS4iA -Substring '120 playlist entries' -TimeoutMs 10000 -Context 'S4i-A playlist count')
    [void](Wait-StatusBarContains -MainEl $mainS4iA -Substring '2 bookmarks' -TimeoutMs 5000 -Context 'S4i-A bookmark count')
    [void](Wait-StatusBarContains -MainEl $mainS4iA -Substring '1 resume position' -TimeoutMs 5000 -Context 'S4i-A position count')

    $plCond4i = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $plElA = $mainS4iA.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond4i)
    if (-not $plElA) { throw "[S4i-A] Could not find 'Playlist' element." }
    $itemsA = $null
    $dlA = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $dlA) {
        $itemsA = & $getS4iPlaylistItems $plElA
        if ($itemsA.Count -eq 120) { break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $itemsA -or $itemsA.Count -ne 120) {
        throw "[S4i-A] Expected 120 UIA playlist items, got $(if ($itemsA) { $itemsA.Count } else { 0 })."
    }
    for ($i = 0; $i -lt 120; $i++) {
        if ($itemsA[$i] -ne $s4iOrderedNames[$i]) {
            throw "[S4i-A] UIA order mismatch at index ${i}: expected '$($s4iOrderedNames[$i])', got '$($itemsA[$i])'."
        }
    }
    Close-Cleanly -Proc $pS4iA -Hwnd $hwndS4iA

    $stateA = (($s4iPy | & $pythonCmd.Source - read_state $s4iHdrDb $s4iManifestPath) | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0 -or $stateA.files.Count -ne 120 -or $stateA.bookmarks -ne 2 -or $stateA.positions -ne 1) {
        throw "[S4i-A] SQLite state mismatch after header recovery."
    }

    # Sub-case B: Single middle leaf page damaged -> exact surviving subset in exact order + count in notice.
    $s4iLeafDb = Join-Path $s4iLeafProfile 'playlist.db'
    Copy-Item -LiteralPath $s4iSeedDb -Destination $s4iLeafDb -Force
    $leafInfo = (($s4iPy | & $pythonCmd.Source - corrupt_mid_leaf $s4iLeafDb $s4iManifestPath) | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0) { throw "[S4i-B] Failed to corrupt middle leaf page." }
    $expectedB = @($leafInfo.surviving)
    $expectedBCount = $expectedB.Count
    if ($expectedBCount -lt 50 -or $expectedBCount -ge 120) {
        throw "[S4i-B] Expected partial surviving count in [50, 119], got $expectedBCount."
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4iLeafProfile, 'Process')
    $pS4iB = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($pS4iB)
    $hwndS4iB = Wait-UntilReady -Proc $pS4iB -ProfileDir $s4iLeafProfile -TimeoutSeconds 60
    $mainS4iB = Get-MainAutomationElement -Hwnd $hwndS4iB -ProcessId $pS4iB.Id

    if ((Get-ChildItem -LiteralPath $s4iLeafProfile -Filter 'playlist.db*.corrupt.*' -ErrorAction SilentlyContinue).Count -eq 0) {
        throw "[S4i-B] Expected quarantined playlist.db.corrupt.* copy."
    }
    [void](Wait-StatusBarContains -MainEl $mainS4iB -Substring "$expectedBCount playlist entries" -TimeoutMs 10000 -Context 'S4i-B playlist count')

    $plElB = $mainS4iB.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond4i)
    if (-not $plElB) { throw "[S4i-B] Could not find 'Playlist' element." }
    $itemsB = $null
    $dlB = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $dlB) {
        $itemsB = & $getS4iPlaylistItems $plElB
        if ($itemsB.Count -eq $expectedBCount) { break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $itemsB -or $itemsB.Count -ne $expectedBCount) {
        throw "[S4i-B] Expected $expectedBCount UIA playlist items, got $(if ($itemsB) { $itemsB.Count } else { 0 })."
    }
    for ($i = 0; $i -lt $expectedBCount; $i++) {
        if ($itemsB[$i] -ne $expectedB[$i]) {
            throw "[S4i-B] UIA order mismatch at index ${i}: expected '$($expectedB[$i])', got '$($itemsB[$i])'."
        }
    }
    Close-Cleanly -Proc $pS4iB -Hwnd $hwndS4iB

    $stateB = (($s4iPy | & $pythonCmd.Source - read_state $s4iLeafDb $s4iManifestPath) | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0 -or $stateB.files.Count -ne $expectedBCount -or $stateB.bookmarks -ne 2 -or $stateB.positions -ne 1) {
        throw "[S4i-B] SQLite state mismatch after middle leaf recovery."
    }

    Write-UiaLog "PLAYLIST_RECOVERY_UIA_OK=True HEADER_RECOVERED=120 PARTIAL_RECOVERED=$expectedBCount ORDER_MATCH=True NOTICE_COUNT_OK=True"    } # session 4i

    if (Test-SessionSelected '4h') {
    # ================================================================
    # Session 4h: Relink Moved Folder (500 files across 10 subfolders)
    # ================================================================
    Write-UiaLog "=== Session 4h: Relink Moved Folder (500 files) ==="
    $s4hProfile = Join-Path $workRoot 's4h_relink_profile'
    $s4hOldRoot = Join-Path $workRoot 'old_lib_500'
    $s4hNewRoot = Join-Path $workRoot 'relocated_500'
    New-Item -ItemType Directory -Force -Path $s4hProfile, $s4hOldRoot | Out-Null
    $pythonCmd4h = Get-Command python -ErrorAction Stop
    $ffmpegCmd4h = Get-Command ffmpeg -ErrorAction Stop

    for ($sub = 0; $sub -lt 10; $sub++) {
        New-Item -ItemType Directory -Force -Path (Join-Path $s4hOldRoot "sub_$sub") | Out-Null
    }
    for ($fi = 0; $fi -lt 500; $fi++) {
        $subDir = Join-Path $s4hOldRoot ('sub_{0}' -f ($fi % 10))
        $fp = Join-Path $subDir ('clip_{0:D3}.mp4' -f $fi)
        if ($fi -eq 150) {
            & $ffmpegCmd4h.Source -y -loglevel error -f lavfi -i "testsrc=size=320x240:rate=5:duration=15" -c:v libx264 -g 5 -pix_fmt yuv420p -movflags +faststart $fp
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path $fp)) { throw "[S4h] ffmpeg failed generating clip_150.mp4." }
        }
        else {
            [System.IO.File]::WriteAllBytes($fp, [byte[]]@(0, 0, 0, 1))
        }
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4hProfile, 'Process')
    $p4h1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4h1)
    $hwnd4h1 = Wait-UntilReady -Proc $p4h1 -ProfileDir $s4hProfile -TimeoutSeconds 60
    Start-Sleep -Milliseconds 400
    Close-Cleanly -Proc $p4h1 -Hwnd $hwnd4h1

    $s4hDb = Join-Path $s4hProfile 'playlist.db'
    if (-not (Test-Path $s4hDb)) { throw "[S4h] playlist.db missing at $s4hDb." }

    $seedPy4h = @'
import os, sqlite3, sys
db_path, old_root = sys.argv[1], sys.argv[2]
con = sqlite3.connect(db_path)
cur = con.cursor()
for fi in range(500):
    sub = os.path.join(old_root, f"sub_{fi % 10}")
    fname = f"clip_{fi:03d}.mp4"
    fpath = os.path.join(sub, fname)
    cur.execute(
        "INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (?, ?, ?, 15000, 1)",
        (fpath, fname, sub),
    )
    bname = "Relinked Scene" if fi == 150 else f"BM_{fi:03d}"
    bpos = 8000 if fi == 150 else 3000 + fi * 10
    cur.execute(
        "INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (?, ?, ?, '2026-12-23T00:00:00Z', '')",
        (fpath, bname, bpos),
    )
    rpos = 6000 if fi == 150 else 5000 + fi * 5
    cur.execute(
        "INSERT OR REPLACE INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (?, ?, 15000, '2026-12-23T00:00:00Z', '')",
        (fpath, rpos),
    )
con.commit()
con.close()
print("SEEDED_500_OK")
'@
    $seedPy4hPath = Join-Path $workRoot 'seed_s4h.py'
    [System.IO.File]::WriteAllText($seedPy4hPath, $seedPy4h, [System.Text.UTF8Encoding]::new($false))
    $seedOut4h = & $pythonCmd4h.Source $seedPy4hPath $s4hDb $s4hOldRoot
    if ($LASTEXITCODE -ne 0) { throw "[S4h] Seeding 500 files failed: $seedOut4h" }

    # Move the entire 500-file library folder so old_lib_500 no longer exists.
    Move-Item -Path $s4hOldRoot -Destination $s4hNewRoot
    if (Test-Path $s4hOldRoot) { throw "[S4h] old_lib_500 should not exist after Move-Item." }

    $s4hAppLog = Join-Path $s4hProfile 'Logs\app.log'
    if (Test-Path $s4hAppLog) { Remove-Item -Path $s4hAppLog -Force -ErrorAction SilentlyContinue }

    $p4h2 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4h2)
    $hwnd4h2 = Wait-UntilReady -Proc $p4h2 -ProfileDir $s4hProfile -TimeoutSeconds 60
    $main4h2 = Get-MainAutomationElement -Hwnd $hwnd4h2 -ProcessId $p4h2.Id
    Start-Sleep -Milliseconds 600

    # Open File > Relink Moved Folder... via keyboard (Alt+F, arrow down, Enter).
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4h2)
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x46) # Alt+F
    $filePopup4h = $null
    $fpDl4h = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $fpDl4h) {
        $popups = Get-PopupMenuItems -MainHwnd $hwnd4h2 -ProcessId $p4h2.Id -ExcludeHwnds $null
        if ($popups -and $popups.Names.Count -gt 0) {
            $filePopup4h = $popups
            break
        }
        Start-Sleep -Milliseconds 80
    }
    if (-not $filePopup4h) { throw "[S4h] Alt+F did not open File popup menu." }
    $relinkMenuIdx = -1
    for ($mi = 0; $mi -lt $filePopup4h.Names.Count; $mi++) {
        if ($filePopup4h.Names[$mi] -like '*Relink*Moved*Folder*') { $relinkMenuIdx = $mi; break }
    }
    if ($relinkMenuIdx -lt 0) {
        throw "[S4h] 'Relink Moved Folder...' not found in File menu ($($filePopup4h.Names -join ', '))."
    }
    for ($k = 0; $k -lt 20; $k++) {
        if ($filePopup4h.Elements[$relinkMenuIdx].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # Down
        Start-Sleep -Milliseconds 50
    }
    Assert-MenuItemFocused -TargetEl $filePopup4h.Elements[$relinkMenuIdx] -ExpectedName $filePopup4h.Names[$relinkMenuIdx] -ProcessId $p4h2.Id -SessionLabel 'S4h' -ActionLabel 'Enter'
    [UiaWin32Helper]::SendKey(0x0D) # Enter

    $relinkWin4h = $null
    $rwDl4h = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $rwDl4h) {
        $relinkWin4h = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4h2.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4h2 -and $_.Title -eq 'Relink Moved Folder' } |
            Select-Object -First 1
        if ($relinkWin4h) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $relinkWin4h) { throw "[S4h] 'Relink Moved Folder' dialog did not open within 10s." }

    $relinkEl4h = [System.Windows.Automation.AutomationElement]::FromHandle($relinkWin4h.Hwnd)
    $oldBoxCond4h = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Original folder path')))
    $newBoxCond4h = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'New folder location')))
    $relinkBtnCond4h = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Relink folder')))
    $textCond4h = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)

    $oldBoxEl4h = $null
    $newBoxEl4h = $null
    $relinkBtnEl4h = $null
    $detDl4h = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $detDl4h) {
        $oldBoxEl4h = $relinkEl4h.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $oldBoxCond4h)
        $newBoxEl4h = $relinkEl4h.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $newBoxCond4h)
        $relinkBtnEl4h = $relinkEl4h.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $relinkBtnCond4h)
        if ($oldBoxEl4h -and $newBoxEl4h -and $relinkBtnEl4h) {
            $vpOld = $oldBoxEl4h.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            if ($vpOld.Current.Value -like '*old_lib_500*') { break }
        }
        Start-Sleep -Milliseconds 120
    }
    if (-not $oldBoxEl4h -or -not $newBoxEl4h -or -not $relinkBtnEl4h) {
        throw "[S4h] Missing controls in Relink Moved Folder dialog."
    }
    $detectedOld = [string]$oldBoxEl4h.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($detectedOld -notlike '*old_lib_500*') {
        throw "[S4h] Expected auto-detected old_lib_500, got '$detectedOld'."
    }

    $newBoxEl4h.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($s4hNewRoot)
    $prevDl4h = [DateTime]::UtcNow.AddSeconds(10)
    $previewOk4h = $false
    while ([DateTime]::UtcNow -lt $prevDl4h) {
        $texts = @($relinkEl4h.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCond4h) | ForEach-Object { [string]$_.Current.Name })
        if (($texts | Where-Object { $_ -match '500' -and $_ -match 'relink' }) -and $relinkBtnEl4h.Current.IsEnabled) {
            $previewOk4h = $true
            break
        }
        Start-Sleep -Milliseconds 120
    }
    if (-not $previewOk4h) {
        throw "[S4h] Preview did not show 500 matching files or Relink button stayed disabled."
    }

    [void][UiaWin32Helper]::SetForegroundWindow($relinkWin4h.Hwnd)
    $relinkBtnEl4h.SetFocus()
    $focusDl4h = [DateTime]::UtcNow.AddSeconds(3)
    while ([DateTime]::UtcNow -lt $focusDl4h) {
        if ($relinkBtnEl4h.Current.HasKeyboardFocus) { break }
        $relinkBtnEl4h.SetFocus()
        Start-Sleep -Milliseconds 60
    }
    if (-not $relinkBtnEl4h.Current.HasKeyboardFocus) {
        throw "[S4h] Relink button did not acquire keyboard focus before Enter."
    }
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> Relink!

    [void](Wait-StatusBarContains -MainEl $main4h2 -Substring 'Relinked 500 entries, 500 bookmarks, and 500 resume positions.' -Context 'Relink 500 files')
    Close-Cleanly -Proc $p4h2 -Hwnd $hwnd4h2

    $verifyPy4h = @'
import os, sqlite3, sys
db_path, old_root, new_root = sys.argv[1], sys.argv[2], sys.argv[3]
con = sqlite3.connect(db_path)
cur = con.cursor()
old_mf = cur.execute("SELECT COUNT(*) FROM MediaFiles WHERE FilePath LIKE ?", (old_root + '%',)).fetchone()[0]
new_mf = cur.execute("SELECT COUNT(*) FROM MediaFiles WHERE FilePath LIKE ?", (new_root + '%',)).fetchone()[0]
old_bm = cur.execute("SELECT COUNT(*) FROM Bookmarks WHERE FilePath LIKE ?", (old_root + '%',)).fetchone()[0]
new_bm = cur.execute("SELECT COUNT(*) FROM Bookmarks WHERE FilePath LIKE ?", (new_root + '%',)).fetchone()[0]
old_pos = cur.execute("SELECT COUNT(*) FROM PlaybackPositions WHERE FilePath LIKE ?", (old_root + '%',)).fetchone()[0]
new_pos = cur.execute("SELECT COUNT(*) FROM PlaybackPositions WHERE FilePath LIKE ?", (new_root + '%',)).fetchone()[0]
clip150 = os.path.join(new_root, "sub_0", "clip_150.mp4")
bm150 = cur.execute("SELECT Name, PositionMs FROM Bookmarks WHERE FilePath = ?", (clip150,)).fetchone()
pos150 = cur.execute("SELECT PositionMs FROM PlaybackPositions WHERE FilePath = ?", (clip150,)).fetchone()
con.close()
assert old_mf == 0 and new_mf == 500, f"MediaFiles old={old_mf} new={new_mf}"
assert old_bm == 0 and new_bm == 500, f"Bookmarks old={old_bm} new={new_bm}"
assert old_pos == 0 and new_pos == 500, f"Positions old={old_pos} new={new_pos}"
assert bm150 == ("Relinked Scene", 8000), f"bm150={bm150}"
assert pos150 == (6000,), f"pos150={pos150}"
print("VERIFY_500_OK")
'@
    $verifyPy4hPath = Join-Path $workRoot 'verify_s4h.py'
    [System.IO.File]::WriteAllText($verifyPy4hPath, $verifyPy4h, [System.Text.UTF8Encoding]::new($false))
    $verifyOut4h = & $pythonCmd4h.Source $verifyPy4hPath $s4hDb $s4hOldRoot $s4hNewRoot
    if ($LASTEXITCODE -ne 0) { throw "[S4h] SQLite verification failed: $verifyOut4h" }

    Write-UiaLog "RELINK_FOLDER_UIA_OK=True ENTRIES=500 BOOKMARKS=500 POSITIONS=500"    } # session 4h

    if (Test-SessionSelected '4g') {
    # --- Session 4g: Find Bookmark anywhere (1,000 bookmarks across 200 files, Ctrl+Shift+F + Enter) ---
    Write-UiaLog "=== Session 4g: Find Bookmark anywhere (1000 bookmarks / 200 files) ==="
    $s4gProfile = Join-Path $workRoot 's4g_find_bookmark_profile'
    $s4gMediaDir = Join-Path $workRoot 's4g_media'
    New-Item -ItemType Directory -Force -Path $s4gProfile, $s4gMediaDir | Out-Null
    $ffmpegCmd4g = Get-Command ffmpeg -ErrorAction Stop
    $pythonCmd4g = Get-Command python -ErrorAction Stop

    $s4gTargetClip = Join-Path $s4gMediaDir 'clip_137.mp4'
    & $ffmpegCmd4g.Source -y -loglevel error -f lavfi -i "testsrc=size=320x240:rate=5:duration=20" -c:v libx264 -g 5 -pix_fmt yuv420p -movflags +faststart $s4gTargetClip
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $s4gTargetClip)) {
        throw "[S4g] Failed to generate clip_137.mp4 via ffmpeg."
    }
    for ($fi = 1; $fi -le 200; $fi++) {
        if ($fi -eq 137) { continue }
        $stubPath = Join-Path $s4gMediaDir ('clip_{0:D3}.mp4' -f $fi)
        [System.IO.File]::WriteAllBytes($stubPath, [byte[]]@(0, 0, 0, 1))
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4gProfile, 'Process')
    $p4g1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4g1)
    $hwnd4g1 = Wait-UntilReady -Proc $p4g1 -ProfileDir $s4gProfile -TimeoutSeconds 60
    Start-Sleep -Milliseconds 600
    Close-Cleanly -Proc $p4g1 -Hwnd $hwnd4g1

    $s4gDb = Join-Path $s4gProfile 'playlist.db'
    if (-not (Test-Path $s4gDb)) { throw "[S4g] playlist.db not initialized at $s4gDb." }

    $seedPy = @'
import os, sqlite3, sys
db_path, media_dir = sys.argv[1], sys.argv[2]
match_files = {12, 45, 88, 137, 160, 181, 199}
con = sqlite3.connect(db_path)
cur = con.cursor()
for fi in range(1, 201):
    fname = f"clip_{fi:03d}.mp4"
    fpath = os.path.join(media_dir, fname)
    dur = 20000 if fi == 137 else 10000
    cur.execute(
        "INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (?, ?, ?, ?, 1)",
        (fpath, fname, media_dir, dur),
    )
    for bi in range(1, 6):
        if fi in match_files and bi == 2:
            bname = "NebulaKey Target" if fi == 137 else f"NebulaKey Clip {fi:03d}"
            pos = 11000 if fi == 137 else bi * 1000
        else:
            bname = f"Scene {fi:03d} Mark {bi}"
            pos = bi * 1000
        cur.execute(
            "INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (?, ?, ?, '2026-12-23T00:00:00Z', '')",
            (fpath, bname, pos),
        )
con.commit()
total_bm = cur.execute("SELECT COUNT(*) FROM Bookmarks").fetchone()[0]
total_mf = cur.execute("SELECT COUNT(*) FROM MediaFiles").fetchone()[0]
con.close()
assert total_bm == 1000, f"expected 1000 bookmarks, got {total_bm}"
assert total_mf == 200, f"expected 200 files, got {total_mf}"
print(f"SEEDED bm={total_bm} mf={total_mf}")
'@
    $seedPyPath = Join-Path $workRoot 'seed_s4g.py'
    [System.IO.File]::WriteAllText($seedPyPath, $seedPy, [System.Text.UTF8Encoding]::new($false))
    $seedOut = & $pythonCmd4g.Source $seedPyPath $s4gDb $s4gMediaDir
    if ($LASTEXITCODE -ne 0) { throw "[S4g] Failed to seed 1000 bookmarks: $seedOut" }

    $s4gAppLog = Join-Path $s4gProfile 'Logs\app.log'
    if (Test-Path $s4gAppLog) { Remove-Item -Path $s4gAppLog -Force -ErrorAction SilentlyContinue }

    $p4g2 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4g2)
    $hwnd4g2 = Wait-UntilReady -Proc $p4g2 -ProfileDir $s4gProfile -TimeoutSeconds 60
    $main4g2 = Get-MainAutomationElement -Hwnd $hwnd4g2 -ProcessId $p4g2.Id
    Start-Sleep -Milliseconds 600

    $playCond4g = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Play')))
    $playEl4g = $main4g2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $playCond4g)
    if (-not $playEl4g) { throw "[S4g] Could not find 'Play' button in MainForm before sending Ctrl+Shift+F." }
    $mainFocused4g = $false
    $mainFocusDl4g = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $mainFocusDl4g) {
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4g2)
        try { $playEl4g.SetFocus() } catch { }
        Start-Sleep -Milliseconds 60
        $fgMain4g = [UiaWin32Helper]::GetForegroundWindow()
        $hasPlayFocus4g = $false
        try { $hasPlayFocus4g = [bool]$playEl4g.Current.HasKeyboardFocus } catch { }
        if ($fgMain4g -eq $hwnd4g2 -and $hasPlayFocus4g) {
            $mainFocused4g = $true
            break
        }
    }
    if (-not $mainFocused4g) {
        Write-UiaLog "[S4g] Warning: Play focus confirmation timed out (fg=$([UiaWin32Helper]::GetForegroundWindow()), expected=$hwnd4g2); proceeding with Ctrl+Shift+F."
    }
    [UiaWin32Helper]::SendCtrlShiftKey(0x46) # Ctrl+Shift+F -> Find Bookmark
    $findWin4g = $null
    $findDl4g = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $findDl4g) {
        $findWin4g = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4g2.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4g2 -and $_.Title -eq 'Find Bookmark' } |
            Select-Object -First 1
        if ($findWin4g) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $findWin4g) { throw "[S4g] Ctrl+Shift+F did not open 'Find Bookmark' dialog within 10s." }

    $findEl4g = [System.Windows.Automation.AutomationElement]::FromHandle($findWin4g.Hwnd)
    $listCond4g = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Matching bookmarks')))
    $textCond4g = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $searchCond4g = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Search bookmark names')))

    $searchEl4g = $null
    $listEl4g = $null
    $statusText4g = ''
    $loadDl4g = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $loadDl4g) {
        $searchEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $searchCond4g)
        $listEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4g)
        $allTexts4g = @($findEl4g.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCond4g) | ForEach-Object { [string]$_.Current.Name })
        $hitStatus = $allTexts4g | Where-Object { $_ -match '1000' -and $_ -match '200' } | Select-Object -First 1
        if ($hitStatus) {
            $statusText4g = $hitStatus
            break
        }
        Start-Sleep -Milliseconds 120
    }
    if (-not $searchEl4g -or -not $listEl4g -or [string]::IsNullOrEmpty($statusText4g)) {
        throw "[S4g] Missing Find Bookmark controls or 1000/200 status (search=$($null -ne $searchEl4g), list=$($null -ne $listEl4g), status='$statusText4g')."
    }

    $searchFocused4g = $false
    $sfDl4g = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $sfDl4g) {
        [void][UiaWin32Helper]::SetForegroundWindow($findWin4g.Hwnd)
        try { $searchEl4g.SetFocus() } catch { }
        Start-Sleep -Milliseconds 60
        $hasSearchFocus4g = $false
        try { $hasSearchFocus4g = [bool]$searchEl4g.Current.HasKeyboardFocus } catch { }
        if ([UiaWin32Helper]::GetForegroundWindow() -eq $findWin4g.Hwnd -and $hasSearchFocus4g) {
            $searchFocused4g = $true
            break
        }
    }
    if (-not $searchFocused4g) {
        throw "[S4g] Could not focus 'Search bookmark names' box before typing (fg=$([UiaWin32Helper]::GetForegroundWindow()), expected=$($findWin4g.Hwnd))."
    }
    [UiaWin32Helper]::SendText('NebulaKey')

    $liCond4g = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $matchItems4g = @()
    $matchNames4g = @()
    $filterDl4g = [DateTime]::UtcNow.AddSeconds(5)
    $statusFiltered4g = ''
    while ([DateTime]::UtcNow -lt $filterDl4g) {
        try {
            $filteredTexts4g = @($findEl4g.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCond4g) | ForEach-Object { [string]$_.Current.Name })
            $hitFiltered = $filteredTexts4g | Where-Object { ($_ -match '\b7\b') -and ($_ -match '1000') } | Select-Object -First 1
            if ($hitFiltered) {
                $statusFiltered4g = $hitFiltered
                break
            }
        }
        catch {
            $ex4g = $_.Exception
            $isTransient4g = ($ex4g -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g -is [System.Runtime.InteropServices.COMException]) -or
                ($ex4g.InnerException -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g.InnerException -is [System.Runtime.InteropServices.COMException])
            if (-not $isTransient4g) { throw }
        }
        Start-Sleep -Milliseconds 80
    }
    while ([DateTime]::UtcNow -lt $filterDl4g) {
        try {
            if (-not $listEl4g) {
                $listEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4g)
                if (-not $listEl4g) {
                    Start-Sleep -Milliseconds 80
                    continue
                }
            }
            $candidateItems4g = @($listEl4g.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond4g))
            if ($candidateItems4g.Count -eq 7) {
                $candidateNames4g = @($candidateItems4g | ForEach-Object { [string]$_.Current.Name })
                if ($candidateNames4g.Count -eq 7) {
                    $matchItems4g = $candidateItems4g
                    $matchNames4g = $candidateNames4g
                    break
                }
            }
        }
        catch {
            $ex4g = $_.Exception
            $isTransient4g = ($ex4g -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g -is [System.Runtime.InteropServices.COMException]) -or
                ($ex4g.InnerException -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g.InnerException -is [System.Runtime.InteropServices.COMException])
            if (-not $isTransient4g) { throw }
            $listEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4g)
        }
        Start-Sleep -Milliseconds 100
    }
    if ($matchItems4g.Count -ne 7) {
        throw "[S4g] Expected exactly 7 matches for 'NebulaKey', got $($matchItems4g.Count) (filteredStatus='$statusFiltered4g')."
    }
    $expectedNames4g = @('NebulaKey Clip 012', 'NebulaKey Clip 045', 'NebulaKey Clip 088', 'NebulaKey Target', 'NebulaKey Clip 160', 'NebulaKey Clip 181', 'NebulaKey Clip 199')
    foreach ($exp in $expectedNames4g) {
        if (-not ($matchNames4g | Where-Object { $_.Contains($exp) })) {
            throw "[S4g] Missing expected match '$exp' in UIA results: $($matchNames4g -join ' || ')"
        }
    }

    $targetIdx4g = -1
    for ($mi = 0; $mi -lt $matchNames4g.Count; $mi++) {
        if ($matchNames4g[$mi].Contains('NebulaKey Target') -and $matchNames4g[$mi].Contains('clip_137.mp4')) {
            $targetIdx4g = $mi
            break
        }
    }
    if ($targetIdx4g -lt 0) {
        throw "[S4g] Could not locate 'NebulaKey Target' / clip_137.mp4 row in UIA results."
    }

    # Move selection down with real Down arrow keys and press Enter.
    $searchFocusedDown4g = $false
    $sfdDl4g = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $sfdDl4g) {
        [void][UiaWin32Helper]::SetForegroundWindow($findWin4g.Hwnd)
        try { $searchEl4g.SetFocus() } catch { }
        Start-Sleep -Milliseconds 60
        $hasSearchFocusDown4g = $false
        try { $hasSearchFocusDown4g = [bool]$searchEl4g.Current.HasKeyboardFocus } catch { }
        if ([UiaWin32Helper]::GetForegroundWindow() -eq $findWin4g.Hwnd -and $hasSearchFocusDown4g) {
            $searchFocusedDown4g = $true
            break
        }
    }
    if (-not $searchFocusedDown4g) {
        throw "[S4g] Could not focus 'Search bookmark names' box before Down arrows (fg=$([UiaWin32Helper]::GetForegroundWindow()), expected=$($findWin4g.Hwnd))."
    }
    for ($step = 0; $step -lt $targetIdx4g; $step++) {
        [UiaWin32Helper]::SendKey(0x28) # VK_DOWN
        Start-Sleep -Milliseconds 100
    }
    $selectedOk4g = $false
    $lastSelIndices4g = @()
    $selDl4g = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $selDl4g) {
        try {
            if (-not $listEl4g) {
                $listEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4g)
                if (-not $listEl4g) {
                    Start-Sleep -Milliseconds 60
                    continue
                }
            }
            $curItems = @($listEl4g.FindAll([System.Windows.Automation.TreeScope]::Children, $liCond4g))
            if ($curItems.Count -eq 7) {
                $curSelIndices = @()
                for ($si = 0; $si -lt $curItems.Count; $si++) {
                    $sp = $curItems[$si].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
                    if ($sp.Current.IsSelected) { $curSelIndices += $si }
                }
                $lastSelIndices4g = $curSelIndices
                if ($curSelIndices -contains $targetIdx4g) {
                    $selectedOk4g = $true
                    break
                }
            }
        }
        catch {
            $ex4g = $_.Exception
            $isTransient4g = ($ex4g -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g -is [System.Runtime.InteropServices.COMException]) -or
                ($ex4g.InnerException -is [System.Windows.Automation.ElementNotAvailableException]) -or
                ($ex4g.InnerException -is [System.Runtime.InteropServices.COMException])
            if (-not $isTransient4g) { throw }
            $listEl4g = $findEl4g.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4g)
        }
        Start-Sleep -Milliseconds 60
    }
    if (-not $selectedOk4g) {
        $fgEnd4g = [UiaWin32Helper]::GetForegroundWindow()
        $searchEndFocus4g = $false
        try { $searchEndFocus4g = [bool]$searchEl4g.Current.HasKeyboardFocus } catch { }
        throw "[S4g] Down arrows did not select row $targetIdx4g ('NebulaKey Target'; selected=[$($lastSelIndices4g -join ',')], fg=$fgEnd4g, expected=$($findWin4g.Hwnd), searchHasFocus=$searchEndFocus4g)."
    }

    [UiaWin32Helper]::SendKey(0x0D) # Enter -> open clip_137.mp4 at 7000 ms
    $closedDl4g = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $closedDl4g) {
        $stillOpen = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4g2.Id) |
            Where-Object { $_.Hwnd -eq $findWin4g.Hwnd } |
            Select-Object -First 1
        if (-not $stillOpen) { break }
        Start-Sleep -Milliseconds 100
    }

    # Verify clip_137.mp4 opens and reaches ~11.0 s (SeekTrackBar ValuePattern is 0..1000 permille).
    $titleDl4g = [DateTime]::UtcNow.AddSeconds(15)
    $openedTitle4g = ''
    while ([DateTime]::UtcNow -lt $titleDl4g) {
        $p4g2.Refresh()
        $openedTitle4g = [string]$p4g2.MainWindowTitle
        if ($openedTitle4g -like '*clip_137.mp4*') { break }
        Start-Sleep -Milliseconds 150
    }
    if ($openedTitle4g -notlike '*clip_137.mp4*') {
        throw "[S4g] MainForm title did not switch to clip_137.mp4 after Enter (got '$openedTitle4g')."
    }

    $seekEl4g = $main4g2.FindFirst(
        [System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')))
    if (-not $seekEl4g) { throw "[S4g] Seek slider not found in MainForm." }

    $elPoll4g = $null
    $posDl4g = [DateTime]::UtcNow.AddSeconds(12)
    while ([DateTime]::UtcNow -lt $posDl4g) {
        $elPoll4g = Get-ElapsedSecondsFromUi -MainEl $main4g2
        if ($elPoll4g.Duration -eq 20 -and $elPoll4g.Elapsed -ge 10 -and $elPoll4g.Elapsed -le 13) { break }
        Start-Sleep -Milliseconds 120
    }
    # Pause playback immediately via Ctrl+P and verify exact elapsed time / slider reading.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4g2)
    [UiaWin32Helper]::SendCtrlKey(0x50)
    Start-Sleep -Milliseconds 350
    $rawFinal = ''
    $vpFinal4g = $null
    if ($seekEl4g.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vpFinal4g)) {
        $rawFinal = [string]([System.Windows.Automation.ValuePattern]$vpFinal4g).Current.Value
    }
    $elapsedObj4g = Get-ElapsedSecondsFromUi -MainEl $main4g2
    if ($elapsedObj4g.Duration -ne 20 -or [Math]::Abs($elapsedObj4g.Elapsed - 11) -gt 1) {
        throw "[S4g] Expected clip_137.mp4 elapsed near 11/20s, got $($elapsedObj4g.Elapsed)/$($elapsedObj4g.Duration) (raw='$($elapsedObj4g.Raw)' seekVp='$rawFinal')."
    }

    [double]$vpParsed4g = -1.0
    if (-not [double]::TryParse($rawFinal, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$vpParsed4g)) {
        throw "[S4g] Seek ValuePattern returned non-numeric value '$rawFinal'."
    }
    [double]$actualSec4g = ($vpParsed4g / 100.0) * 20.0
    if ([Math]::Abs($actualSec4g - 11.0) -gt 1.5) {
        throw "[S4g] Expected clip_137.mp4 Seek ValuePattern near 55% (11.0s), got raw='$rawFinal' (${actualSec4g}s) elapsed=$($elapsedObj4g.Elapsed)s."
    }

    Close-Cleanly -Proc $p4g2 -Hwnd $hwnd4g2
    $finalFmt4g = '{0:F3}' -f $actualSec4g
    Write-UiaLog "FIND_BOOKMARK_UIA_OK=True TOTAL_BOOKMARKS=1000 TOTAL_FILES=200 QUERY=NebulaKey MATCHES=7 TARGET_FILE=clip_137.mp4 TARGET_MS=11000 ACTUAL_S=$finalFmt4g ELAPSED_S=$($elapsedObj4g.Elapsed) SEEK_VP=$rawFinal"
    } # session 4g

    if (Test-SessionSelected '4p') {
    # --- Session 4p: Fast bulk removal under an attached UIA client (read all cells first) ---
    Write-UiaLog "=== Session 4p: Fast removal under screen reader (read all cells, delete 500/1000 <= 2s) ==="
    $s4pProfile = Join-Path $workRoot 's4p_fast_removal_profile'
    $s4pMediaDir = Join-Path $workRoot 's4p_media'
    New-Item -ItemType Directory -Force -Path $s4pProfile, $s4pMediaDir | Out-Null
    $pythonCmd4p = Get-Command python -ErrorAction Stop
    [System.IO.File]::WriteAllText((Join-Path $s4pProfile 'settings.json'), '{"SettingsVersion":"11","PlayOnAdd":false,"ResumePlayback":false}', [System.Text.UTF8Encoding]::new($false))
    for ($i = 0; $i -lt 1000; $i++) {
        [System.IO.File]::WriteAllBytes((Join-Path $s4pMediaDir ('entry_{0:D4}.mp4' -f $i)), [byte[]]@(0, 0, 0, 1))
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4pProfile, 'Process')
    $p4pInit = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4pInit)
    $hwnd4pInit = Wait-UntilReady -Proc $p4pInit -ProfileDir $s4pProfile -TimeoutSeconds 45
    Close-Cleanly -Proc $p4pInit -Hwnd $hwnd4pInit

    $s4pDbPath = Join-Path $s4pProfile 'playlist.db'
    $seed4pPy = @"
import os, sqlite3, sys
con = sqlite3.connect(sys.argv[1])
md = sys.argv[2]
for i in range(1000):
    fn = f'entry_{i:04d}.mp4'
    con.execute('INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (?,?,?,10000,1)', (os.path.join(md, fn), fn, md))
con.commit()
con.execute('PRAGMA wal_checkpoint(TRUNCATE);')
con.close()
"@
    $seed4pPy | & $pythonCmd4p.Source - $s4pDbPath $s4pMediaDir
    if ($LASTEXITCODE -ne 0) {
        throw "[S4p] Failed to seed 1000 playlist entries."
    }

    $s4pLogPath = Join-Path $s4pProfile 'Logs\app.log'
    Remove-Item -Path $s4pLogPath -Force -ErrorAction SilentlyContinue
    $p4p = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4p)
    $hwnd4p = Wait-UntilReady -Proc $p4p -ProfileDir $s4pProfile -TimeoutSeconds 45
    $main4p = Get-MainAutomationElement -Hwnd $hwnd4p -ProcessId $p4p.Id
    $plCond4p = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $itemCond4p = New-Object System.Windows.Automation.OrCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    $plEl4p = $null
    $items4p = $null
    $dl4p = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $dl4p) {
        $plEl4p = $main4p.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond4p)
        if ($plEl4p) {
            $items4p = $plEl4p.FindAll([System.Windows.Automation.TreeScope]::Children, $itemCond4p)
            if ($items4p -and $items4p.Count -eq 1000) { break }
        }
        Start-Sleep -Milliseconds 150
    }
    if (-not $plEl4p -or -not $items4p -or $items4p.Count -ne 1000) {
        $got = if ($items4p) { $items4p.Count } else { 0 }
        throw "[S4p] Expected 1000 playlist items, got $got."
    }

    # Read every cell of all 1,000 rows like a screen reader / UIA client.
    $readSw4p = [System.Diagnostics.Stopwatch]::StartNew()
    $cellsRead4p = 0
    for ($i = 0; $i -lt 1000; $i++) {
        $row = $items4p.Item($i)
        $cells = $row.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
        for ($c = 0; $c -lt $cells.Count; $c++) {
            [void]$cells.Item($c).Current.Name
            $cellsRead4p++
        }
    }
    $readSw4p.Stop()
    if ($cellsRead4p -lt 19000) {
        throw "[S4p] Expected at least 19000 UIA cells read, got $cellsRead4p."
    }
    Write-UiaLog "[S4p] Read all $cellsRead4p UIA cells in $([int]$readSw4p.ElapsedMilliseconds)ms"

    # Select indices 100..599 (500 rows)
    $items4p.Item(100).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    for ($i = 101; $i -lt 600; $i++) {
        $items4p.Item($i).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
    }
    $selCount4p = $plEl4p.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection().Length
    if ($selCount4p -ne 500) {
        throw "[S4p] Expected 500 selected rows before Delete, got $selCount4p."
    }

    $sbCond4p = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::StatusBar)
    $sb4p = $main4p.FindFirst([System.Windows.Automation.TreeScope]::Children, $sbCond4p)
    if (-not $sb4p) {
        $sb4p = $main4p.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $sbCond4p)
    }
    if (-not $sb4p) {
        throw "[S4p] Could not locate StatusBar before Delete."
    }
    $txtCond4p = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4p)
    $plEl4p.SetFocus()
    Start-Sleep -Milliseconds 100

    $asked4p = New-Object System.Collections.Generic.List[string]
    $stopWatch4p = [UiaWin32Helper]::WatchAnswers($hwnd4p)
    $delSw4p = [System.Diagnostics.Stopwatch]::StartNew()
    [UiaWin32Helper]::SendKey(0x2E) # VK_DELETE
    $delStatusSeen = $false
    $delDl4p = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $delDl4p) {
        $askedAt4p = $delSw4p.ElapsedMilliseconds
        $texts = $sb4p.FindAll([System.Windows.Automation.TreeScope]::Children, $txtCond4p)
        $asked4p.Add("$askedAt4p-$($delSw4p.ElapsedMilliseconds)")
        for ($t = 0; $t -lt $texts.Count; $t++) {
            if ([string]$texts.Item($t).Current.Name -match 'Removed 500 items from playlist') {
                $delStatusSeen = $true
                break
            }
        }
        if ($delStatusSeen) { break }
        Start-Sleep -Milliseconds 25
    }
    $delSw4p.Stop()
    $busy4p = $stopWatch4p.Invoke()
    $deleteMs4p = [int]$delSw4p.ElapsedMilliseconds
    if (-not $delStatusSeen) {
        throw "[S4p] StatusBar did not show 'Removed 500 items from playlist' within 15s (elapsed=${deleteMs4p}ms)."
    }

    $remUia4p = $plEl4p.FindAll([System.Windows.Automation.TreeScope]::Children, $itemCond4p).Count
    $remDb4p = [int](("import sqlite3,sys; c=sqlite3.connect(sys.argv[1]); print(c.execute('SELECT COUNT(*) FROM MediaFiles WHERE InPlaylist=1').fetchone()[0])" | & $pythonCmd4p.Source - $s4pDbPath).Trim())
    if ($remUia4p -ne 500 -or $remDb4p -ne 500) {
        throw "[S4p] Expected UIA=500 and DB=500 after Delete, got UIA=$remUia4p DB=$remDb4p."
    }
    if ($deleteMs4p -gt 2000) {
        throw "[S4p] Removing 500 of 1,000 entries after reading $cellsRead4p cells took ${deleteMs4p}ms (limit 2000ms; window without an answer: $busy4p; status bar asked: $asked4p)."
    }

    # Undo (Ctrl+Z) must restore all 1,000 entries cleanly.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4p)
    $plEl4p.SetFocus()
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendCtrlKey(0x5A)
    [void](Wait-StatusBarContains -MainEl $main4p -Substring 'Undid removal of 500 playlist items' -TimeoutMs 10000 -Context 'S4p Ctrl+Z')
    $restoredUia4p = $plEl4p.FindAll([System.Windows.Automation.TreeScope]::Children, $itemCond4p).Count
    if ($restoredUia4p -ne 1000) {
        throw "[S4p] Expected 1000 items after Ctrl+Z, got $restoredUia4p."
    }

    Close-Cleanly -Proc $p4p -Hwnd $hwnd4p
    Write-UiaLog "FAST_REMOVAL_UIA_OK=True CELLS_READ=$cellsRead4p DELETE_MS=$deleteMs4p BUSY='$busy4p' REMAINING_UIA=$remUia4p REMAINING_DB=$remDb4p RESTORED_UIA=$restoredUia4p"
    } # session 4p

    # Session 4q: the Play Next queue, reordered from the keyboard, plays in that order after a restart
    if (Test-SessionSelected '4q') {
    Write-UiaLog "Starting Session 4q (Persistent Play Next queue)..."
    $s4qMediaDir = Join-Path $workRoot 's_115_pn_media'
    $s4qProfile = Join-Path $workRoot 's_115_pn_profile'
    New-Item -ItemType Directory -Force -Path $s4qMediaDir, $s4qProfile | Out-Null

    $s4qBase = Join-Path $s4qMediaDir '_tmpl.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=128x96:rate=5:duration=2' -c:v libx264 -preset ultrafast -pix_fmt yuv420p $s4qBase
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4qBase)) {
        throw "[S4q] Failed to generate template clip."
    }
    $s4qNames = @('alpha.mp4', 'beta.mp4', 'gamma.mp4', 'delta.mp4')
    $s4qPaths = @()
    foreach ($nm in $s4qNames) {
        $dst = Join-Path $s4qMediaDir $nm
        Copy-Item -LiteralPath $s4qBase -Destination $dst -Force
        $s4qPaths += $dst
    }
    Remove-Item -LiteralPath $s4qBase -Force -ErrorAction SilentlyContinue

    $s4qSettingsPath = Join-Path $s4qProfile 'settings.json'
    [System.IO.File]::WriteAllText($s4qSettingsPath, '{"SettingsVersion":"11","PlayOnAdd":false,"ResumePlayback":false}', (New-Object System.Text.UTF8Encoding($false)))

    # Seed launch #1 to initialize genuine schema playlist.db.
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4qProfile, 'Process')
    $p4qSeed = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4qSeed)
    $hwnd4qSeed = Wait-UntilReady -Proc $p4qSeed -ProfileDir $s4qProfile -TimeoutSeconds 60
    Close-Cleanly -Proc $p4qSeed -Hwnd $hwnd4qSeed

    $s4qDb = Join-Path $s4qProfile 'playlist.db'
    $s4qSeedPy = @'
import os, sqlite3, sys
db_path = sys.argv[1]
paths = sys.argv[2:]
con = sqlite3.connect(db_path)
try:
    for fp in paths:
        con.execute(
            'INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (?,?,?,?,?,?,?,?,1);',
            (fp, os.path.basename(fp), os.path.dirname(fp), 2000, '', '', '', ''))
    con.commit()
finally:
    con.close()
'@
    $null = ($s4qSeedPy | & $pythonCmd.Source - $s4qDb @s4qPaths)
    if ($LASTEXITCODE -ne 0) { throw "[S4q] Failed to seed playlist.db." }

    # Delete stale app.log before relaunching on the same profile.
    $s4qLog = Join-Path (Join-Path $s4qProfile 'Logs') 'app.log'
    if (Test-Path -LiteralPath $s4qLog) { Remove-Item -LiteralPath $s4qLog -Force }

    # Launch #1b: queue beta, gamma, delta; open Ctrl+Shift+Q; reorder via keyboard to delta, gamma, beta.
    $p4q1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4q1)
    $hwnd4q1 = Wait-UntilReady -Proc $p4q1 -ProfileDir $s4qProfile -TimeoutSeconds 60
    $main4q1 = Get-MainAutomationElement -Hwnd $hwnd4q1 -ProcessId $p4q1.Id

    $plCond4q = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')
    $plEl4q = $main4q1.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond4q)
    if (-not $plEl4q) { throw "[S4q] Missing Playlist control." }

    $rowCond4q = New-Object System.Windows.Automation.OrCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    $dl4qRows = [DateTime]::UtcNow.AddSeconds(15)
    $rows4q = $null
    while ([DateTime]::UtcNow -lt $dl4qRows) {
        $rows4q = $plEl4q.FindAll([System.Windows.Automation.TreeScope]::Children, $rowCond4q)
        if ($rows4q.Count -eq 4) { break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $rows4q -or $rows4q.Count -ne 4) {
        throw "[S4q] Expected 4 playlist rows, got $(if ($rows4q) { $rows4q.Count } else { 0 })."
    }

    foreach ($idx in @(1, 2, 3)) {
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4q1)
        $plEl4q.SetFocus()
        Start-Sleep -Milliseconds 60
        $selPat = $rows4q.Item($idx).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $selPat.Select()
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x51) # Q
        Start-Sleep -Milliseconds 120
    }

    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4q1)
    [UiaWin32Helper]::SendCtrlShiftKey(0x51) # Ctrl+Shift+Q -> Manage Play Next Queue
    $dlgWin4q = $null
    $dl4qDlg = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dl4qDlg) {
        $dlgWin4q = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4q1.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4q1 -and $_.Title -eq 'Manage Play Next Queue' } |
            Select-Object -First 1
        if ($dlgWin4q) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $dlgWin4q) { throw "[S4q] Ctrl+Shift+Q did not open Manage Play Next Queue dialog." }

    $dlgEl4q = [System.Windows.Automation.AutomationElement]::FromHandle($dlgWin4q.Hwnd)
    $listCond4q = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Play Next queue entries')
    $listEl4q = $dlgEl4q.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4q)
    if (-not $listEl4q) { throw "[S4q] Missing 'Play Next queue entries' ListBox." }

    $getQueueTexts = {
        param($El)
        $ic = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $items = $El.FindAll([System.Windows.Automation.TreeScope]::Children, $ic)
        $out = @()
        for ($qi = 0; $qi -lt $items.Count; $qi++) { $out += [string]$items.Item($qi).Current.Name }
        return ,$out
    }

    $initQ = & $getQueueTexts $listEl4q
    if (($initQ -join '|') -ne '1. beta.mp4|2. gamma.mp4|3. delta.mp4') {
        throw "[S4q] Unexpected initial queue order: $($initQ -join '|')"
    }

    [void][UiaWin32Helper]::SetForegroundWindow($dlgWin4q.Hwnd)
    $listEl4q.SetFocus()
    Start-Sleep -Milliseconds 80
    # Move delta (index 2) to index 0: Down, Down, Alt+Up, Alt+Up.
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendAltKey(0x26); Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x26); Start-Sleep -Milliseconds 120
    # Now [delta, beta, gamma] with delta (0) selected; move gamma (2) to index 1: Down, Down, Alt+Up.
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendKey(0x28); Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendAltKey(0x26); Start-Sleep -Milliseconds 120

    $reorderedQ = & $getQueueTexts $listEl4q
    if (($reorderedQ -join '|') -ne '1. delta.mp4|2. gamma.mp4|3. beta.mp4') {
        throw "[S4q] Unexpected reordered queue: $($reorderedQ -join '|')"
    }

    [UiaWin32Helper]::SendKey(0x1B) # Esc closes dialog
    Start-Sleep -Milliseconds 200
    Close-Cleanly -Proc $p4q1 -Hwnd $hwnd4q1

    $savedSettings1 = Get-Content -LiteralPath $s4qSettingsPath -Raw | ConvertFrom-Json
    $savedNames1 = @($savedSettings1.PlayNextQueue | ForEach-Object { [System.IO.Path]::GetFileName($_) })
    if (($savedNames1 -join ',') -ne 'delta.mp4,gamma.mp4,beta.mp4') {
        throw "[S4q] settings.json PlayNextQueue mismatch after close: $($savedNames1 -join ',')"
    }

    # Restart (Launch #2) after deleting stale app.log.
    if (Test-Path -LiteralPath $s4qLog) { Remove-Item -LiteralPath $s4qLog -Force }
    $p4q2 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4q2)
    $hwnd4q2 = Wait-UntilReady -Proc $p4q2 -ProfileDir $s4qProfile -TimeoutSeconds 60
    $main4q2 = Get-MainAutomationElement -Hwnd $hwnd4q2 -ProcessId $p4q2.Id
    $plEl4q2 = $main4q2.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $plCond4q)
    if (-not $plEl4q2) { throw "[S4q] Missing Playlist control after restart." }

    $waitTitleContains4q = {
        param([string]$Needle, [string]$Label)
        $dl = [DateTime]::UtcNow.AddSeconds(12)
        $last = ''
        while ([DateTime]::UtcNow -lt $dl) {
            $sb = New-Object System.Text.StringBuilder 512
            [void][UiaWin32Helper]::GetWindowText($hwnd4q2, $sb, $sb.Capacity)
            $last = $sb.ToString()
            if ($last.IndexOf($Needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return }
            Start-Sleep -Milliseconds 120
        }
        throw "[S4q][$Label] Window title did not contain '$Needle'. Last: '$last'"
    }

    $playedAfterRestart = @()
    foreach ($expectedFile in @('delta.mp4', 'gamma.mp4', 'beta.mp4')) {
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4q2)
        $plEl4q2.SetFocus()
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x4E) # N
        & $waitTitleContains4q $expectedFile "PlayNext_$expectedFile"
        $playedAfterRestart += $expectedFile
        Start-Sleep -Milliseconds 150
    }

    Close-Cleanly -Proc $p4q2 -Hwnd $hwnd4q2
    $savedSettings2 = Get-Content -LiteralPath $s4qSettingsPath -Raw | ConvertFrom-Json
    if (@($savedSettings2.PlayNextQueue).Count -ne 0) {
        throw "[S4q] Expected empty PlayNextQueue after draining, found $(@($savedSettings2.PlayNextQueue).Count)."
    }

    Write-UiaLog "PLAY_NEXT_PERSIST_UIA_OK=True QUEUED=3 REORDERED=delta.mp4,gamma.mp4,beta.mp4 PLAYED_AFTER_RESTART=$($playedAfterRestart -join ',') QUEUE_EMPTY_AFTER_DRAIN=True"
    } # session 4q

    # Session 4r: a watched folder adds new files, marks deleted ones, and finds what changed while the program was closed
    if (Test-SessionSelected '4r') {
    Write-UiaLog "Starting Session 4r (Watched folders)..."
    $s4rProfile = Join-Path $workRoot 's4r_profile'
    $s4rWatched = Join-Path $workRoot 's4r_watched'
    $s4rStaging = Join-Path $workRoot 's4r_staging\Season 1.5'
    New-Item -ItemType Directory -Force -Path $s4rProfile, $s4rWatched, $s4rStaging | Out-Null
    $s4rClip = Join-Path $s4rStaging 'gamma.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=128x96:rate=5:duration=2' -c:v libx264 -preset ultrafast -pix_fmt yuv420p $s4rClip
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4rClip)) { throw "[S4r] Failed to generate the clip." }
    foreach ($name in @('alpha.mp4', 'beta.mp4', 'removed.mp4')) { Copy-Item -LiteralPath $s4rClip -Destination (Join-Path $s4rWatched $name) }
    $s4rSpare = Join-Path $workRoot 's4r_staging\spare.bin'
    Copy-Item -LiteralPath $s4rClip -Destination $s4rSpare
    $s4rSettings = @{ SettingsVersion = '11'; PlayOnAdd = $false; ResumePlayback = $false; WatchedFolders = @($s4rWatched) } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4rProfile 'settings.json'), $s4rSettings, (New-Object System.Text.UTF8Encoding($false)))
    $s4rDb = Join-Path $s4rProfile 'playlist.db'
    $s4rLog = Join-Path $s4rProfile 'Logs\app.log'
    $countSql4r = "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT COUNT(*) FROM MediaFiles WHERE InPlaylist=1').fetchone()[0])"
    $rowCond4r = New-Object System.Windows.Automation.OrCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    $listCond4r = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')

    $waitRows4r = {
        param($MainEl, [string]$Expected, [string]$Label)
        $deadline = [DateTime]::UtcNow.AddSeconds(25)
        $names = @()
        while ([DateTime]::UtcNow -lt $deadline) {
            $list = $MainEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4r)
            if ($list) {
                $rows = $list.FindAll([System.Windows.Automation.TreeScope]::Children, $rowCond4r)
                $names = @(for ($i = 0; $i -lt $rows.Count; $i++) { [string]$rows.Item($i).Current.Name }) | Sort-Object
                if ((@($names) -join '|') -eq $Expected) { return }
            }
            Start-Sleep -Milliseconds 150
        }
        throw "[S4r][$Label] Expected rows '$Expected', got '$(@($names) -join '|')'."
    }

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4rProfile, 'Process')
    $p4r1 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4r1)
    $hwnd4r1 = Wait-UntilReady -Proc $p4r1 -ProfileDir $s4rProfile -TimeoutSeconds 60
    $main4r1 = Get-MainAutomationElement -Hwnd $hwnd4r1 -ProcessId $p4r1.Id
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4|removed.mp4' 'FilesThatWereThere'

    # Moving a folder in is one event for the folder and none for its files.
    Move-Item -LiteralPath $s4rStaging -Destination (Join-Path $s4rWatched 'Season 1.5')
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4|gamma.mp4|removed.mp4' 'FolderMovedIn'

    Remove-Item -LiteralPath (Join-Path $s4rWatched 'beta.mp4') -Force
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4 (missing)|gamma.mp4|removed.mp4' 'FileDeleted'
    Copy-Item -LiteralPath $s4rSpare -Destination (Join-Path $s4rWatched 'beta.mp4')
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4|gamma.mp4|removed.mp4' 'FileIsBack'

    # Tools > Watched Folders... from the keyboard: the folder is in the list, and the checkbox can be switched on.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4r1)
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x54) # Alt+T
    $popup4r = $null
    $deadline4r = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline4r -and -not $popup4r) {
        $found = Get-PopupMenuItems -MainHwnd $hwnd4r1 -ProcessId $p4r1.Id -ExcludeHwnds $null
        if ($found -and $found.Names.Count -gt 0) { $popup4r = $found } else { Start-Sleep -Milliseconds 80 }
    }
    if (-not $popup4r) { throw "[S4r] Alt+T did not open the Tools menu." }
    $menuIdx4r = [array]::IndexOf([string[]]@($popup4r.Names | ForEach-Object { if ($_ -like 'Watched*Folders*') { 'match' } else { $_ } }), 'match')
    if ($menuIdx4r -lt 0) { throw "[S4r] 'Watched Folders...' is not in the Tools menu ($($popup4r.Names -join ', '))." }
    for ($k = 0; $k -lt 25; $k++) {
        if ($popup4r.Elements[$menuIdx4r].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # Down
        Start-Sleep -Milliseconds 50
    }
    Assert-MenuItemFocused -TargetEl $popup4r.Elements[$menuIdx4r] -ExpectedName $popup4r.Names[$menuIdx4r] -ProcessId $p4r1.Id -SessionLabel 'S4r' -ActionLabel 'Enter'
    [UiaWin32Helper]::SendKey(0x0D) # Enter
    $dialog4r = $null
    $deadline4r = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline4r -and -not $dialog4r) {
        $dialog4r = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4r1.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4r1 -and $_.Title -eq 'Watched Folders' } | Select-Object -First 1
        if (-not $dialog4r) { Start-Sleep -Milliseconds 100 }
    }
    if (-not $dialog4r) { throw "[S4r] The Watched Folders dialog did not open." }
    $dialogEl4r = [System.Windows.Automation.AutomationElement]::FromHandle($dialog4r.Hwnd)
    $folderItem4r = $dialogEl4r.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $s4rWatched)))
    if (-not $folderItem4r) { throw "[S4r] The dialog does not list '$s4rWatched'." }
    [UiaWin32Helper]::SendAltKey(0x57) # Alt+W: Also watch folders that I add
    Start-Sleep -Milliseconds 150
    [UiaWin32Helper]::SendKey(0x0D) # Enter: OK
    Start-Sleep -Milliseconds 400

    # What the user removes stays out, also after a restart.
    $list4r = $main4r1.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $listCond4r)
    $removedRow4r = $list4r.FindFirst([System.Windows.Automation.TreeScope]::Children, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'removed.mp4')))
    if (-not $removedRow4r) { throw "[S4r] There is no row for removed.mp4." }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4r1)
    $list4r.SetFocus()
    ([System.Windows.Automation.SelectionItemPattern]$removedRow4r.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Start-Sleep -Milliseconds 150
    [UiaWin32Helper]::SendKey(0x2E) # Delete
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4|gamma.mp4' 'RemovedByUser'
    Start-Sleep -Seconds 2
    & $waitRows4r $main4r1 'alpha.mp4|beta.mp4|gamma.mp4' 'RemovedStaysOut'
    Close-Cleanly -Proc $p4r1 -Hwnd $hwnd4r1
    $saved4r = Get-Content -LiteralPath (Join-Path $s4rProfile 'settings.json') -Raw | ConvertFrom-Json
    if (-not $saved4r.WatchAddedFolders) { throw "[S4r] The checkbox was not saved." }

    # While the program is closed, a folder is deleted and a file is added.
    Remove-Item -LiteralPath (Join-Path $s4rWatched 'Season 1.5') -Recurse -Force
    Copy-Item -LiteralPath $s4rSpare -Destination (Join-Path $s4rWatched 'delta.mp4')
    if (Test-Path -LiteralPath $s4rLog) { Remove-Item -LiteralPath $s4rLog -Force }
    $p4r2 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4r2)
    $hwnd4r2 = Wait-UntilReady -Proc $p4r2 -ProfileDir $s4rProfile -TimeoutSeconds 60
    $main4r2 = Get-MainAutomationElement -Hwnd $hwnd4r2 -ProcessId $p4r2.Id
    & $waitRows4r $main4r2 'alpha.mp4|beta.mp4|delta.mp4|gamma.mp4 (missing)' 'ChangedWhileClosed'
    Close-Cleanly -Proc $p4r2 -Hwnd $hwnd4r2
    $count4r = [int](Invoke-SqliteQueryJson -DbPath $s4rDb -PythonCode $countSql4r)
    if ($count4r -ne 4) { throw "[S4r] Expected 4 saved entries, got $count4r." }

    # A drive with a watched folder can still be ejected. This takes a virtual drive, and so administrator rights, as in CI.
    $isAdmin4r = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin4r) {
        Write-UiaLog "WATCHED_DRIVE_EJECT=NotChecked (needs administrator rights)"
    }
    else {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class DriveEject {
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint device, string id, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Query_And_Remove_SubTreeW(uint device, out int vetoType, StringBuilder vetoName, int length, int flags);
    /// <summary>What Windows does for "Safely remove": empty when the device is gone, or else who refused.</summary>
    public static string TryRemove(string id) {
        uint device;
        int result = CM_Locate_DevNodeW(out device, id, 0);
        if (result != 0) return "no such device: " + result;
        int vetoType;
        var vetoName = new StringBuilder(260);
        result = CM_Query_And_Remove_SubTreeW(device, out vetoType, vetoName, vetoName.Capacity, 1);
        return result == 0 ? "" : "result " + result + ", refused by type " + vetoType + " " + vetoName;
    }
}
'@
        $disk4rFile = Join-Path $workRoot 's4r_drive.vhdx'
        # Windows can keep the letter of an ejected drive for a while, so this takes one that was never used here.
        $usedLetters4r = (Get-Item 'HKLM:\SYSTEM\MountedDevices').Property
        $letter4r = @('R', 'S', 'T', 'U', 'V', 'W') | Where-Object { -not (Test-Path "${_}:\") -and "\DosDevices\${_}:" -notin $usedLetters4r } | Select-Object -First 1
        if (-not $letter4r) { throw "[S4r] No drive letter is free." }
        $diskpart4r = Join-Path $workRoot 's4r_diskpart.txt'
        [System.IO.File]::WriteAllLines($diskpart4r, @("create vdisk file=`"$disk4rFile`" maximum=64 type=expandable", 'attach vdisk', 'create partition primary', 'format fs=ntfs quick label=watched', "assign letter=$letter4r"))
        $made4r = & diskpart.exe /s $diskpart4r 2>&1
        if ($LASTEXITCODE -ne 0) { throw "[S4r] The virtual drive could not be made: $($made4r -join ' ')" }
        try {
            $onDrive4r = "${letter4r}:\films"
            New-Item -ItemType Directory -Force -Path $onDrive4r | Out-Null
            Copy-Item -LiteralPath $s4rSpare -Destination (Join-Path $onDrive4r 'epsilon.mp4')
            $disk4r = Get-Partition -DriveLetter $letter4r | Get-Disk
            $device4r = (Get-CimInstance Win32_DiskDrive -Filter "Index=$($disk4r.Number)").PNPDeviceID

            # First the proof that this check can fail: a program that only watches the folder keeps the drive.
            $plainWatcher4r = New-Object System.IO.FileSystemWatcher $onDrive4r
            $plainWatcher4r.EnableRaisingEvents = $true
            $refusal4r = [DriveEject]::TryRemove($device4r)
            $plainWatcher4r.Dispose()
            if (-not $refusal4r) { throw "[S4r] The drive was ejected although a program was watching a folder on it." }

            $s4rDriveProfile = Join-Path $workRoot 's4r_drive_profile'
            New-Item -ItemType Directory -Force -Path $s4rDriveProfile | Out-Null
            $driveSettings4r = @{ SettingsVersion = '11'; PlayOnAdd = $false; ResumePlayback = $false; WatchedFolders = @($onDrive4r) } | ConvertTo-Json -Compress
            [System.IO.File]::WriteAllText((Join-Path $s4rDriveProfile 'settings.json'), $driveSettings4r, (New-Object System.Text.UTF8Encoding($false)))
            [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4rDriveProfile, 'Process')
            $p4r3 = Start-Process -FilePath $resolvedExe -PassThru
            $spawnedProcs.Add($p4r3)
            $hwnd4r3 = Wait-UntilReady -Proc $p4r3 -ProfileDir $s4rDriveProfile -TimeoutSeconds 60
            $main4r3 = Get-MainAutomationElement -Hwnd $hwnd4r3 -ProcessId $p4r3.Id
            & $waitRows4r $main4r3 'epsilon.mp4' 'FileOnDrive'
            Start-Sleep -Seconds 3
            # Windows itself can hold a new drive for a moment, for example to scan it.
            $tries4r = 0
            do {
                if ($tries4r -gt 0) { Start-Sleep -Seconds 3 }
                $tries4r++
                $result4r = [DriveEject]::TryRemove($device4r)
            } while ($result4r -and $tries4r -lt 5)
            if ($result4r) { throw "[S4r] The drive of a watched folder could not be ejected: $result4r" }
            & $waitRows4r $main4r3 'epsilon.mp4 (missing)' 'DriveEjected'
            Close-Cleanly -Proc $p4r3 -Hwnd $hwnd4r3
            Write-UiaLog "WATCHED_DRIVE_EJECT_OK=True TRIES=$tries4r PLAIN_WATCHER_REFUSED='$refusal4r'"
        }
        finally {
            [System.IO.File]::WriteAllLines($diskpart4r, @("select vdisk file=`"$disk4rFile`"", 'detach vdisk'))
            $null = & diskpart.exe /s $diskpart4r 2>&1
        }
    }
    Write-UiaLog "WATCHED_FOLDERS_UIA_OK=True MOVED_IN=gamma.mp4 MISSING_AND_BACK=beta.mp4 REMOVED_STAYS_OUT=removed.mp4 WHILE_CLOSED=delta.mp4,gamma.mp4 SAVED=$count4r"
    } # session 4r

    # Session 4s: Playback > Save Clip... via keyboard alone at 150% text size
    if (Test-SessionSelected '4s') {
    Write-UiaLog "Starting Session 4s (Save Clip via keyboard at 150% text size)..."
    $s4sProfile = Join-Path $workRoot 's4s_profile'
    $s4sMediaDir = Join-Path $workRoot 's4s_media'
    New-Item -ItemType Directory -Force -Path $s4sProfile, $s4sMediaDir | Out-Null
    $s4sSource = Join-Path $s4sMediaDir 'clip_src.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=320x240:rate=30:duration=10' -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=10' -c:v libx264 -preset ultrafast -g 60 -sc_threshold 0 -pix_fmt yuv420p -c:a aac -shortest $s4sSource
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4sSource)) { throw "[S4s] Failed to generate test video." }
    $s4sSourceHashBefore = (Get-FileHash -LiteralPath $s4sSource -Algorithm SHA256).Hash
    $s4sOutClip = Join-Path $s4sMediaDir 'saved_from_uia.mp4'

    $s4sSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; TextSizePercent = 150 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4sProfile 'settings.json'), $s4sSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4sProfile, 'Process')

    $p4s = Start-Process -FilePath $resolvedExe -ArgumentList @($s4sSource) -PassThru
    $spawnedProcs.Add($p4s)
    $hwnd4s = Wait-UntilReady -Proc $p4s -ProfileDir $s4sProfile -TimeoutSeconds 60
    $main4s = Get-MainAutomationElement -Hwnd $hwnd4s -ProcessId $p4s.Id

    Wait-UntilClipPlays -MainEl $main4s -Context 'S4s'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4s)
    [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
    Start-Sleep -Milliseconds 400

    # Helper: jump via Ctrl+G Go to Time dialog
    $jump4s = {
        param([string]$TimeText)
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4s)
        [UiaWin32Helper]::SendCtrlKey(0x47) # Ctrl+G
        $gtWin4s = $null
        $dl = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $dl -and -not $gtWin4s) {
            $gtWin4s = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4s.Id) |
                Where-Object { $_.Hwnd -ne $hwnd4s -and $_.Title -eq 'Go to Time' } | Select-Object -First 1
            if (-not $gtWin4s) { Start-Sleep -Milliseconds 80 }
        }
        if (-not $gtWin4s) { throw "[S4s] Ctrl+G did not open Go to Time for '$TimeText' (status: [$((Get-StatusBarTexts -MainEl $main4s) -join ' || ')])." }
        [void][UiaWin32Helper]::SetForegroundWindow($gtWin4s.Hwnd)
        Start-Sleep -Milliseconds 100
        [UiaWin32Helper]::SendCtrlKey(0x41) # Ctrl+A
        Start-Sleep -Milliseconds 50
        [UiaWin32Helper]::SendText($TimeText)
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        $dlClose = [DateTime]::UtcNow.AddSeconds(6)
        while ([DateTime]::UtcNow -lt $dlClose -and [UiaWin32Helper]::IsWindowVisible($gtWin4s.Hwnd)) {
            Start-Sleep -Milliseconds 80
        }
        Start-Sleep -Milliseconds 350
    }

    # Mark A at 00:02.500 and B at 00:06.500 via keyboard alone.
    & $jump4s '00:02.500'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4s)
    [UiaWin32Helper]::SendShiftKey(0x41) # Shift+A
    [void](Wait-StatusBarContains -MainEl $main4s -Substring 'A-B repeat: A set' -Context 'S4s Mark A')

    & $jump4s '00:06.500'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4s)
    [UiaWin32Helper]::SendShiftKey(0x42) # Shift+B
    [void](Wait-StatusBarContains -MainEl $main4s -Substring 'A-B repeat:' -Context 'S4s Mark B')

    # Open Playback > Save Clip... via Alt+P and Down arrows.
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4s)
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x50) # Alt+P
    $popup4s = $null
    $dlMenu4s = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $dlMenu4s -and -not $popup4s) {
        $found = Get-PopupMenuItems -MainHwnd $hwnd4s -ProcessId $p4s.Id -ExcludeHwnds $null
        if ($found -and $found.Names.Count -gt 0) { $popup4s = $found } else { Start-Sleep -Milliseconds 80 }
    }
    if (-not $popup4s) { throw "[S4s] Alt+P did not open Playback menu." }
    $clipIdx4s = [array]::IndexOf([string[]]@($popup4s.Names | ForEach-Object { if ($_ -like 'Save Clip*') { 'match' } else { $_ } }), 'match')
    if ($clipIdx4s -lt 0) { throw "[S4s] 'Save Clip...' not found in Playback menu ($($popup4s.Names -join ', '))." }
    for ($k = 0; $k -lt 30; $k++) {
        if ($popup4s.Elements[$clipIdx4s].Current.HasKeyboardFocus) { break }
        [UiaWin32Helper]::SendKey(0x28) # Down
        Start-Sleep -Milliseconds 50
    }
    Assert-MenuItemFocused -TargetEl $popup4s.Elements[$clipIdx4s] -ExpectedName $popup4s.Names[$clipIdx4s] -ProcessId $p4s.Id -SessionLabel 'S4s' -ActionLabel 'Enter'
    [UiaWin32Helper]::SendKey(0x0D) # Enter

    # Wait for Save Clip dialog and verify 150% layout has zero clipping + expected controls.
    $clipDlg4s = $null
    $dlDlg4s = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $dlDlg4s -and -not $clipDlg4s) {
        $clipDlg4s = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4s.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4s -and $_.Title -eq 'Save Clip' -and $_.ClassName -ne '#32770' } |
            Select-Object -First 1
        if (-not $clipDlg4s) { Start-Sleep -Milliseconds 100 }
    }
    if (-not $clipDlg4s) { throw "[S4s] Save Clip dialog did not open within 15s." }
    $clipDlgEl4s = [System.Windows.Automation.AutomationElement]::FromHandle($clipDlg4s.Hwnd)
    $clipIssues4s = @(Test-NoCaptionClipping -RootEl $clipDlgEl4s -Walker $walker -ContextLabel 'SaveClip150' -FontSizePt 13.5)
    if ($clipIssues4s.Count -gt 0) {
        throw "[S4s] Save Clip @ 150% clipping: $($clipIssues4s -join '; ')"
    }
    $exactCb4s = $clipDlgEl4s.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Exact start (slower)')))
    if (-not $exactCb4s) { throw "[S4s] 'Exact start (slower)' checkbox not found in Save Clip dialog." }

    # Toggle Exact start checkbox on and back off by keyboard (Alt+E) to verify keyboard operability.
    [void][UiaWin32Helper]::SetForegroundWindow($clipDlg4s.Hwnd)
    Start-Sleep -Milliseconds 100
    [UiaWin32Helper]::SendAltKey(0x45) # Alt+E -> check
    Start-Sleep -Milliseconds 120
    [UiaWin32Helper]::SendAltKey(0x45) # Alt+E -> uncheck (fast stream copy)
    Start-Sleep -Milliseconds 120

    # Press Enter (Save As...) -> drive SaveFileDialog by keyboard.
    [UiaWin32Helper]::SendAltKey(0x53) # Alt+S -> Save As...
    $saveDlg4s = $null
    $dlSave4s = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $dlSave4s -and -not $saveDlg4s) {
        $saveDlg4s = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4s.Id) |
            Where-Object { $_.ClassName -eq '#32770' } | Select-Object -First 1
        if (-not $saveDlg4s) { Start-Sleep -Milliseconds 100 }
    }
    if (-not $saveDlg4s) { throw "[S4s] Save Clip SaveFileDialog did not open within 10s." }
    $editHwnd4s = [IntPtr]::Zero
    $dlEdit4s = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $dlEdit4s -and $editHwnd4s -eq [IntPtr]::Zero) {
        $editHwnd4s = [UiaWin32Helper]::FindSaveDialogFileNameEdit($saveDlg4s.Hwnd, 'clip_src_clip')
        if ($editHwnd4s -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 100 }
    }
    if ($editHwnd4s -eq [IntPtr]::Zero) {
        $childDump4s = [UiaWin32Helper]::GetDialogChildTexts($saveDlg4s.Hwnd) -join ' | '
        throw "[S4s] Could not locate SaveFileDialog File name Edit containing 'clip_src_clip'. Texts: [$childDump4s]"
    }
    $targetPath4s = '"' + $s4sOutClip + '"'
    [void][UiaWin32Helper]::SetForegroundWindow($saveDlg4s.Hwnd)
    Start-Sleep -Milliseconds 80
    [void][UiaWin32Helper]::ClickControlCenter($editHwnd4s)
    Start-Sleep -Milliseconds 80
    [UiaWin32Helper]::SendCtrlKey(0x41) # Ctrl+A
    Start-Sleep -Milliseconds 50
    [UiaWin32Helper]::SendKey(0x08)     # BackSpace
    Start-Sleep -Milliseconds 50
    [UiaWin32Helper]::SendText($targetPath4s)
    Start-Sleep -Milliseconds 150
    [void][UiaWin32Helper]::SetForegroundWindow($saveDlg4s.Hwnd)
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> Save

    # Wait for Save Clip dialog to close and status bar to confirm save.
    $dlDone4s = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $dlDone4s -and [UiaWin32Helper]::IsWindowVisible($clipDlg4s.Hwnd)) {
        Start-Sleep -Milliseconds 150
    }
    if ([UiaWin32Helper]::IsWindowVisible($clipDlg4s.Hwnd)) {
        throw "[S4s] Save Clip dialog remained open after 30s."
    }
    [void](Wait-StatusBarContains -MainEl $main4s -Substring 'Saved clip to saved_from_uia.mp4' -Context 'S4s Saved clip')
    if (-not (Test-Path -LiteralPath $s4sOutClip)) { throw "[S4s] Output clip '$s4sOutClip' was not created." }
    & $ffmpegCmd.Source -v error -i $s4sOutClip -f null -
    if ($LASTEXITCODE -ne 0) { throw "[S4s] FFmpeg failed to decode saved clip '$s4sOutClip'." }
    $s4sSourceHashAfter = (Get-FileHash -LiteralPath $s4sSource -Algorithm SHA256).Hash
    if ($s4sSourceHashBefore -ne $s4sSourceHashAfter) { throw "[S4s] Original source file was modified!" }

    Close-Cleanly -Proc $p4s -Hwnd $hwnd4s
    Write-UiaLog "SAVE_CLIP_150_UIA_OK=True OUT=saved_from_uia.mp4 CLIPPED=0"
    } # session 4s

    # Session 4t: Seek bar preview window (keyboard , / . / Enter / Esc + screen reader announcement + hover above bar at 150% text size)
    if (Test-SessionSelected '4t') {
    Write-UiaLog "Starting Session 4t (Seek bar preview at 150% text size)..."
    $s4tProfile = Join-Path $workRoot 's4t_profile'
    $s4tMedia = Join-Path $workRoot 's4t_media'
    New-Item -ItemType Directory -Force -Path $s4tProfile, $s4tMedia | Out-Null
    $s4tClip = Join-Path $s4tMedia 'preview_clip.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=320x180:rate=30:duration=20' -c:v libx264 -preset ultrafast -g 30 -pix_fmt yuv420p $s4tClip
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4tClip)) { throw "[S4t] Failed to generate 20s test clip." }
    $s4tSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; TextSizePercent = 150 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4tProfile 'settings.json'), $s4tSettings, (New-Object System.Text.UTF8Encoding($false)))

    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4tProfile, 'Process')
    $p4t = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4tClip`"" -PassThru
    $spawnedProcs.Add($p4t)
    $hwnd4t = Wait-UntilReady -Proc $p4t -ProfileDir $s4tProfile -TimeoutSeconds 60
    $main4t = Get-MainAutomationElement -Hwnd $hwnd4t -ProcessId $p4t.Id
    $seekCond4t = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')

    # Wait until media duration is loaded (00:20 in Seek HelpText), then pause.
    $seekEl4t = $null
    $durDl4t = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $durDl4t) {
        $seekEl4t = $main4t.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond4t)
        if ($seekEl4t) {
            $ht = [string]$seekEl4t.Current.HelpText
            if ($ht -match '/\s*00:20') { break }
        }
        Start-Sleep -Milliseconds 150
    }
    if (-not $seekEl4t -or ([string]$seekEl4t.Current.HelpText) -notmatch '/\s*00:20') {
        throw "[S4t] Seek bar did not reach 00:20 duration; HelpText='$(if ($seekEl4t) { $seekEl4t.Current.HelpText } else { '<null>' })'."
    }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4t)
    [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
    Start-Sleep -Milliseconds 400

    $findPreviewWin4t = {
        [UiaWin32Helper]::GetVisibleWindowsForProcess($p4t.Id) |
            Where-Object { $_.Hwnd -ne $hwnd4t -and $_.Title -eq 'Seek preview' } |
            Select-Object -First 1
    }

    $listener4t = New-Object UiaNotificationListener ($hwnd4t)
    try {
        # Fit MainForm well above the Windows taskbar (720px on 1024x768 runners) at 150% text size.
        [void][UiaWin32Helper]::MoveWindow($hwnd4t, 40, 20, 940, 660, $true)
        Start-Sleep -Milliseconds 150
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4t)
        $seekEl4t.SetFocus()
        Start-Sleep -Milliseconds 150
        if (-not $seekEl4t.Current.HasKeyboardFocus) {
            throw "[S4t] Could not focus Seek slider."
        }

        # Step preview forward 5 times with '.' (VK_OEM_PERIOD = 0xBE); at 20s duration, 1% clamped to 1s -> >= 5s forward.
        for ($step = 0; $step -lt 5; $step++) {
            [UiaWin32Helper]::SendKey(0xBE)
            Start-Sleep -Milliseconds 120
        }

        $previewWin4t = $null
        $prevDl4t = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $prevDl4t) {
            $previewWin4t = & $findPreviewWin4t
            if ($previewWin4t) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $previewWin4t) { throw "[S4t] Seek preview window did not appear on '.' key." }

        # Verify preview sits above the seek bar and does not steal foreground focus from MainForm.
        $seekRect4t = $seekEl4t.Current.BoundingRectangle
        $prevRc4t = New-Object UiaWin32Helper+WIN_RECT
        if (-not [UiaWin32Helper]::GetWindowRect($previewWin4t.Hwnd, [ref]$prevRc4t)) {
            throw "[S4t] GetWindowRect failed for Seek preview window."
        }
        if ($prevRc4t.Bottom -gt ([int]$seekRect4t.Top + 2)) {
            throw "[S4t] Seek preview window is not above Seek bar (preview.Bottom=$($prevRc4t.Bottom), seek.Top=$([int]$seekRect4t.Top))."
        }
        $fg4t = [UiaWin32Helper]::GetForegroundWindow()
        if ($fg4t -ne $hwnd4t) {
            throw "[S4t] Seek preview window stole foreground focus (fg=0x$($fg4t.ToInt64().ToString('X')), main=0x$($hwnd4t.ToInt64().ToString('X')))."
        }

        # Verify screen-reader announcement was raised.
        $annDl4t = [DateTime]::UtcNow.AddSeconds(5)
        $previewAnn4t = $null
        $allNotifs4t = New-Object System.Collections.Generic.List[string]
        while ([DateTime]::UtcNow -lt $annDl4t -and -not $previewAnn4t) {
            foreach ($msg in $listener4t.DrainMessages()) {
                $allNotifs4t.Add($msg)
                if ($msg -like 'Preview *') { $previewAnn4t = $msg }
            }
            if (-not $previewAnn4t) { Start-Sleep -Milliseconds 100 }
        }
        if (-not $previewAnn4t) {
            throw "[S4t] No 'Preview ...' UIA notification received after '.' steps (got: $($allNotifs4t -join ' | '))."
        }

        # Press Esc: preview disappears and MainForm remains open/focused.
        [UiaWin32Helper]::SendKey(0x1B)
        $hideDl4t = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $hideDl4t -and (& $findPreviewWin4t)) { Start-Sleep -Milliseconds 80 }
        if (& $findPreviewWin4t) { throw "[S4t] Esc did not close the Seek preview window." }

        # Step forward 8 times with '.' and press Enter -> jumps forward and closes preview.
        $helpBefore4t = [string]$seekEl4t.Current.HelpText
        for ($step = 0; $step -lt 8; $step++) {
            [UiaWin32Helper]::SendKey(0xBE)
            Start-Sleep -Milliseconds 100
        }
        $prevDl4t2 = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $prevDl4t2 -and -not (& $findPreviewWin4t)) { Start-Sleep -Milliseconds 80 }
        if (-not (& $findPreviewWin4t)) { throw "[S4t] Seek preview window did not reopen on '.'." }
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        $jumpDl4t = [DateTime]::UtcNow.AddSeconds(10)
        $helpAfter4t = ''
        while ([DateTime]::UtcNow -lt $jumpDl4t) {
            $helpAfter4t = [string]$seekEl4t.Current.HelpText
            if (-not (& $findPreviewWin4t) -and $helpAfter4t -ne $helpBefore4t -and $helpAfter4t -match '^00:(0[6-9]|1[0-9])') {
                break
            }
            Start-Sleep -Milliseconds 120
        }
        if (& $findPreviewWin4t) { throw "[S4t] Enter did not close the Seek preview window." }
        if ($helpAfter4t -eq $helpBefore4t -or $helpAfter4t -notmatch '^00:(0[6-9]|1[0-9])') {
            throw "[S4t] Enter did not jump to preview time (before='$helpBefore4t', after='$helpAfter4t')."
        }

        # Verify mouse hover over seek bar opens preview above bar and moving away closes it.
        $seekRect4t = $seekEl4t.Current.BoundingRectangle
        $midX4t = [int]($seekRect4t.Left + ($seekRect4t.Width * 0.5))
        $midY4t = [int]($seekRect4t.Top + ($seekRect4t.Height * 0.5))
        [UiaWin32Helper]::SendMouseMove($midX4t, $midY4t)
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendMouseMove($midX4t + 4, $midY4t)
        $hoverDl4t = [DateTime]::UtcNow.AddSeconds(8)
        $hoverWin4t = $null
        while ([DateTime]::UtcNow -lt $hoverDl4t) {
            $hoverWin4t = & $findPreviewWin4t
            if ($hoverWin4t) { break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $hoverWin4t) {
            $curPt = New-Object UiaWin32Helper+WIN_POINT
            [void][UiaWin32Helper]::GetCursorPos([ref]$curPt)
            $ptHwnd = [UiaWin32Helper]::WindowFromPoint($curPt)
            $ptCls = New-Object System.Text.StringBuilder 64
            [void][UiaWin32Helper]::GetClassName($ptHwnd, $ptCls, $ptCls.Capacity)
            throw "[S4t] Mouse hover over Seek bar did not open Seek preview window (seekRect=$($seekRect4t.Left),$($seekRect4t.Top),$($seekRect4t.Width)x$($seekRect4t.Height) target=$midX4t,$midY4t cursor=$($curPt.X),$($curPt.Y) hwndAtPt=0x$($ptHwnd.ToInt64().ToString('X')) cls='$($ptCls.ToString())')."
        }

        # Move mouse away and verify preview closes.
        [UiaWin32Helper]::SendMouseMove([int]$seekRect4t.Left, [int]($seekRect4t.Top - 220))
        Start-Sleep -Milliseconds 60
        [UiaWin32Helper]::SendMouseMove([int]$seekRect4t.Left + 4, [int]($seekRect4t.Top - 220))
        $leaveDl4t = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $leaveDl4t -and (& $findPreviewWin4t)) { Start-Sleep -Milliseconds 80 }
        if (& $findPreviewWin4t) { throw "[S4t] Moving mouse off Seek bar did not close Seek preview window." }

        # Verify seek cache directory received PNG file(s).
        $seekCacheDir4t = Join-Path $s4tProfile 'thumbnails\seek'
        $cacheDl4t = [DateTime]::UtcNow.AddSeconds(5)
        $cachedPngs4t = @()
        while ([DateTime]::UtcNow -lt $cacheDl4t) {
            if (Test-Path -LiteralPath $seekCacheDir4t) {
                $cachedPngs4t = @(Get-ChildItem -LiteralPath $seekCacheDir4t -Filter '*.png' -File -ErrorAction SilentlyContinue)
                if ($cachedPngs4t.Count -ge 1) { break }
            }
            Start-Sleep -Milliseconds 120
        }
        if ($cachedPngs4t.Count -lt 1) {
            throw "[S4t] Expected at least one cached seek preview PNG under '$seekCacheDir4t'."
        }

        Write-UiaLog "SEEK_BAR_PREVIEW_UIA_OK=True ANN='$previewAnn4t' JUMP='$helpBefore4t'->'$helpAfter4t' CACHED_PNGS=$($cachedPngs4t.Count)"
    }
    finally {
        try { $listener4t.Dispose() } catch { }
    }
    Close-Cleanly -Proc $p4t -Hwnd $hwnd4t
    } # session 4t

    # Session 4u: a mirrored video of a front camera is upright with neither FFmpeg nor ffprobe on PATH (still saved with Shift+S)
    if (Test-SessionSelected '4u') {
    Write-UiaLog "Starting Session 4u (Mirrored video without FFmpeg on PATH)..."
    $s4uProfile = Join-Path $workRoot 's4u_profile'
    $s4uMedia = Join-Path $workRoot 's4u_media'
    $s4uStills = Join-Path $workRoot 's4u_stills'
    New-Item -ItemType Directory -Force -Path $s4uProfile, $s4uMedia, $s4uStills | Out-Null
    # Red, green / blue, white. The matrix turns the picture by a quarter and mirrors it: white, green / blue, red.
    $s4uBase = Join-Path $s4uMedia 'base.mp4'
    $s4uClip = Join-Path $s4uMedia 'front_camera.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'color=c=black:s=160x128:r=30:d=20' -vf "format=rgb24,geq=r='if(lt(X,80),if(lt(Y,64),235,16),if(lt(Y,64),16,235))':g='if(lt(X,80),16,235)':b='if(lt(Y,64),16,235)',format=yuv420p" -c:v libx264 -preset ultrafast -g 30 -pix_fmt yuv420p $s4uBase
    if ($LASTEXITCODE -ne 0) { throw "[S4u] Failed to generate the test video." }
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -display_rotation 90 -display_hflip -i $s4uBase -c copy $s4uClip
    if ($LASTEXITCODE -ne 0) { throw "[S4u] Failed to generate the mirrored test video." }
    $s4uSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; SnapshotDirectory = $s4uStills } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4uProfile 'settings.json'), $s4uSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4uProfile, 'Process')

    $path4u = $env:PATH
    try {
        $env:PATH = [Environment]::SystemDirectory
        foreach ($tool in 'ffmpeg', 'ffprobe') {
            if (Get-Command $tool -ErrorAction SilentlyContinue) { throw "[S4u] $tool is still on PATH." }
        }
        $p4u = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4uClip`"" -PassThru
    }
    finally {
        $env:PATH = $path4u
    }
    $spawnedProcs.Add($p4u)
    $hwnd4u = Wait-UntilReady -Proc $p4u -ProfileDir $s4uProfile -TimeoutSeconds 60
    $main4u = Get-MainAutomationElement -Hwnd $hwnd4u -ProcessId $p4u.Id
    $seekCond4u = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Seek')
    $help4u = ''
    $playDl4u = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $playDl4u -and $help4u -notmatch '^00:(0[1-9]|1[0-9])\s*/\s*00:20') {
        $seekEl4u = $main4u.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $seekCond4u)
        if ($seekEl4u) { $help4u = [string]$seekEl4u.Current.HelpText }
        Start-Sleep -Milliseconds 150
    }
    if ($help4u -notmatch '^00:(0[1-9]|1[0-9])\s*/\s*00:20') { throw "[S4u] The video does not play; HelpText='$help4u'." }
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4u)
    [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
    Start-Sleep -Milliseconds 400
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4u)
    [UiaWin32Helper]::SendShiftKey(0x53) # Shift+S -> Save Still Frame
    [void](Wait-StatusBarContains -MainEl $main4u -Substring 'Saved still frame' -Context 'S4u Still saved')
    $still4u = @(Get-ChildItem -LiteralPath $s4uStills -Filter '*.png' -File)
    if ($still4u.Count -ne 1) { throw "[S4u] Expected one still, found $($still4u.Count)." }
    $bmp4u = New-Object System.Drawing.Bitmap($still4u[0].FullName)
    try {
        $size4u = "$($bmp4u.Width)x$($bmp4u.Height)"
        $corners4u = ''
        foreach ($y in 0.18, 0.82) {
            foreach ($x in 0.18, 0.82) {
                $c = $bmp4u.GetPixel([int]($bmp4u.Width * $x), [int]($bmp4u.Height * $y))
                $bright = "$([int]($c.R -gt 150))$([int]($c.G -gt 150))$([int]($c.B -gt 150))"
                $corners4u += switch ($bright) { '100' { 'R' } '010' { 'G' } '001' { 'B' } '111' { 'W' } default { '?' } }
            }
        }
    }
    finally {
        $bmp4u.Dispose()
    }
    if ($size4u -ne '128x160' -or $corners4u -ne 'WGBR') { throw "[S4u] The still is $size4u with the corners $corners4u instead of 128x160 with WGBR." }
    Close-Cleanly -Proc $p4u -Hwnd $hwnd4u
    Write-UiaLog "MIRRORED_WITHOUT_FFMPEG_UIA_OK=True STILL=$size4u CORNERS=$corners4u"
    } # session 4u

    # Session 4v: several clips in one go, from the keyboard alone at 150% text size
    if (Test-SessionSelected '4v') {
    Write-UiaLog "Starting Session 4v (Several clips via keyboard at 150% text size)..."
    $s4vProfile = Join-Path $workRoot 's4v_profile'
    $s4vMedia = Join-Path $workRoot 's4v_media'
    New-Item -ItemType Directory -Force -Path $s4vProfile, $s4vMedia | Out-Null
    $s4vSource = Join-Path $s4vMedia 'clip_src.mp4'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=320x240:rate=30:duration=20' -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=20' -c:v libx264 -preset ultrafast -g 60 -sc_threshold 0 -pix_fmt yuv420p -c:a aac -shortest $s4vSource
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4vSource)) { throw "[S4v] Failed to generate test video." }
    # The first of the numbered names is taken already.
    $s4vTaken = Join-Path $s4vMedia 'clip_src_clip1.mp4'
    [System.IO.File]::WriteAllText($s4vTaken, 'not a video')

    $s4vSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; TextSizePercent = 150 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4vProfile 'settings.json'), $s4vSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4vProfile, 'Process')
    $p4v = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4vSource`"" -PassThru
    $spawnedProcs.Add($p4v)
    $hwnd4v = Wait-UntilReady -Proc $p4v -ProfileDir $s4vProfile -TimeoutSeconds 60
    $main4v = Get-MainAutomationElement -Hwnd $hwnd4v -ProcessId $p4v.Id
    Wait-UntilClipPlays -MainEl $main4v -Context 'S4v'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4v)
    [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
    Start-Sleep -Milliseconds 400

    $waitWindow4v = {
        param([string]$Title, [bool]$SystemDialog)
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ([DateTime]::UtcNow -lt $deadline) {
            $win = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4v.Id) |
                Where-Object { $_.Hwnd -ne $hwnd4v -and $_.Title -eq $Title -and ($_.ClassName -eq '#32770') -eq $SystemDialog } |
                Select-Object -First 1
            if ($win) {
                [void][UiaWin32Helper]::SetForegroundWindow($win.Hwnd)
                Start-Sleep -Milliseconds 300
                return $win.Hwnd
            }
            Start-Sleep -Milliseconds 100
        }
        $open = @([UiaWin32Helper]::GetVisibleWindowsForProcess($p4v.Id) | ForEach-Object { "$($_.ClassName) '$($_.Title)'" }) -join ' | '
        throw "[S4v] The window '$Title' did not open within 15s. Open: [$open]"
    }
    $waitClosed4v = {
        param([IntPtr]$Hwnd, [string]$What, [int]$Seconds)
        $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
        while ([DateTime]::UtcNow -lt $deadline -and [UiaWin32Helper]::IsWindowVisible($Hwnd)) { Start-Sleep -Milliseconds 100 }
        if ([UiaWin32Helper]::IsWindowVisible($Hwnd)) { throw "[S4v] $What was still open after $Seconds s." }
    }
    $jump4v = {
        param([string]$TimeText)
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4v)
        [UiaWin32Helper]::SendCtrlKey(0x47) # Ctrl+G
        $goTo = & $waitWindow4v 'Go to Time' $false
        [UiaWin32Helper]::SendCtrlKey(0x41) # Ctrl+A
        [UiaWin32Helper]::SendText($TimeText)
        Start-Sleep -Milliseconds 80
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        & $waitClosed4v $goTo 'Go to Time' 6
        Start-Sleep -Milliseconds 350
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4v)
    }
    $mark4v = {
        param([string]$From, [string]$To)
        & $jump4v $From
        [UiaWin32Helper]::SendShiftKey(0x41) # Shift+A
        [void](Wait-StatusBarContains -MainEl $main4v -Substring 'A-B repeat: A set' -Context "S4v A $From")
        & $jump4v $To
        [UiaWin32Helper]::SendShiftKey(0x42) # Shift+B
        [void](Wait-StatusBarContains -MainEl $main4v -Substring 'A-B repeat: A-B ' -Context "S4v B $To")
        Start-Sleep -Milliseconds 200
    }
    # Playback > Save Clip..., and the item itself when it is not to be opened.
    $saveClipItem4v = {
        param([bool]$Open)
        [void][UiaWin32Helper]::SetForegroundWindow($hwnd4v)
        Start-Sleep -Milliseconds 150
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P
        $popup = $null
        $deadline = [DateTime]::UtcNow.AddSeconds(6)
        while ([DateTime]::UtcNow -lt $deadline -and -not $popup) {
            $found = Get-PopupMenuItems -MainHwnd $hwnd4v -ProcessId $p4v.Id -ExcludeHwnds $null
            if ($found -and $found.Names.Count -gt 0) { $popup = $found } else { Start-Sleep -Milliseconds 80 }
        }
        if (-not $popup) { throw "[S4v] Alt+P did not open the Playback menu." }
        $item = $popup.Elements | Where-Object { $_.Current.Name -like 'Save Clip*' } | Select-Object -First 1
        if (-not $item) { throw "[S4v] 'Save Clip...' not found in the Playback menu ($($popup.Names -join ', '))." }
        if (-not $Open) {
            $enabled = [bool]$item.Current.IsEnabled
            [UiaWin32Helper]::SendKey(0x1B)
            Start-Sleep -Milliseconds 60
            [UiaWin32Helper]::SendKey(0x1B)
            Start-Sleep -Milliseconds 60
            return $enabled
        }
        for ($k = 0; $k -lt 40 -and -not $item.Current.HasKeyboardFocus; $k++) {
            [UiaWin32Helper]::SendKey(0x28) # Down
            Start-Sleep -Milliseconds 50
        }
        Assert-MenuItemFocused -TargetEl $item -ExpectedName ([string]$item.Current.Name) -ProcessId $p4v.Id -SessionLabel 'S4v' -ActionLabel 'Enter'
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        return (& $waitWindow4v 'Save Clip' $false)
    }
    $listItems4v = {
        param([IntPtr]$Hwnd)
        $el = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
        $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        return @($el.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond) | ForEach-Object { [string]$_.Current.Name })
    }
    $heard4v = New-Object System.Collections.Generic.List[string]
    $hear4v = {
        param($Listener, [string]$Expected)
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $deadline) {
            $new = @($Listener.DrainMessages())
            foreach ($msg in $new) { $heard4v.Add($msg) }
            if ($new -contains $Expected) { return }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4v] '$Expected' was not announced (heard: $($heard4v -join ' | '))."
    }

    if (& $saveClipItem4v $false) { throw "[S4v] 'Save Clip...' is enabled with neither a range nor a list." }

    & $mark4v '00:01.000' '00:02.500'
    $dlg4v = & $saveClipItem4v $true
    $listener4v = New-Object UiaNotificationListener ($dlg4v)
    try {
        [UiaWin32Helper]::SendAltKey(0x41) # Alt+A -> Add to List
        & $hear4v $listener4v 'Added. Clips in the list: 1'
    }
    finally {
        $listener4v.Dispose()
    }
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    & $waitClosed4v $dlg4v 'Save Clip' 5
    [UiaWin32Helper]::SendShiftKey(0x43) # Shift+C -> no range
    [void](Wait-StatusBarContains -MainEl $main4v -Substring 'A-B repeat cleared' -Context 'S4v clear')

    & $mark4v '00:04.000' '00:05.500'
    $dlg4v = & $saveClipItem4v $true
    $listener4v = New-Object UiaNotificationListener ($dlg4v)
    try {
        [UiaWin32Helper]::SendAltKey(0x41) # Alt+A
        & $hear4v $listener4v 'Added. Clips in the list: 2'
        [UiaWin32Helper]::SendAltKey(0x45) # Alt+E -> Exact start
        [UiaWin32Helper]::SendAltKey(0x41) # Alt+A
        & $hear4v $listener4v 'Added. Clips in the list: 3'
        $clipIssues4v = @(Test-NoCaptionClipping -RootEl ([System.Windows.Automation.AutomationElement]::FromHandle($dlg4v)) -Walker $walker -ContextLabel 'SaveClips150' -FontSizePt 13.5)
        if ($clipIssues4v.Count -gt 0) { throw "[S4v] Save Clip with a list @ 150% clipping: $($clipIssues4v -join '; ')" }
        # The list from the keyboard: Alt+P goes to it, and Delete removes the marked clip (the second one, copied).
        [UiaWin32Helper]::SendAltKey(0x50)
        [UiaWin32Helper]::SendKey(0x24) # Home
        [UiaWin32Helper]::SendKey(0x28) # Down
        [UiaWin32Helper]::SendKey(0x2E) # Delete
        & $hear4v $listener4v 'Removed. Clips in the list: 2'
        $items4v = (& $listItems4v $dlg4v) -join ' | '
        if ($items4v -ne '00:01 to 00:02.500, starts at 00:00 | 00:04 to 00:05.500, exact start') { throw "[S4v] The list holds [$items4v]." }
    }
    finally {
        $listener4v.Dispose()
    }
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    & $waitClosed4v $dlg4v 'Save Clip' 5

    # The list stays without a range, and Enter saves all of it.
    [UiaWin32Helper]::SendShiftKey(0x43) # Shift+C
    [void](Wait-StatusBarContains -MainEl $main4v -Substring 'A-B repeat cleared' -Context 'S4v clear at the end')
    $dlg4v = & $saveClipItem4v $true
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> Save All...
    $folder4v = & $waitWindow4v 'Folder for the Clips' $true
    Start-Sleep -Milliseconds 700
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> the folder of the video
    & $waitClosed4v $folder4v 'Folder for the Clips' 10
    $question4v = & $waitWindow4v 'Save Clip' $true
    [UiaWin32Helper]::SendKey(0x0D) # Enter -> Keep them
    & $waitClosed4v $question4v 'The question about existing files' 10
    & $waitClosed4v $dlg4v 'Save Clip' 60
    [void](Wait-StatusBarContains -MainEl $main4v -Substring 'Saved 2 clips in ' -Context 'S4v saved')

    $names4v = @(Get-ChildItem -LiteralPath $s4vMedia -File | Sort-Object Name | ForEach-Object Name) -join ','
    if ($names4v -ne 'clip_src.mp4,clip_src_clip1.mp4,clip_src_clip2.mp4,clip_src_clip3.mp4') { throw "[S4v] The folder holds $names4v." }
    if ([System.IO.File]::ReadAllText($s4vTaken) -ne 'not a video') { throw "[S4v] The existing file was replaced." }
    foreach ($n in 2, 3) {
        & $ffmpegCmd.Source -v error -xerror -i (Join-Path $s4vMedia "clip_src_clip$n.mp4") -f null -
        if ($LASTEXITCODE -ne 0) { throw "[S4v] FFmpeg cannot decode clip $n." }
    }
    if (& $saveClipItem4v $false) { throw "[S4v] Saved clips are still in the list." }

    # Two ranges as one file, the later one first.
    foreach ($range4v in @(@('00:01.000', '00:02.500', 1), @('00:08.000', '00:09.500', 2))) {
        & $mark4v $range4v[0] $range4v[1]
        $dlg4v = & $saveClipItem4v $true
        $listener4v = New-Object UiaNotificationListener ($dlg4v)
        try {
            [UiaWin32Helper]::SendAltKey(0x41) # Alt+A
            & $hear4v $listener4v "Added. Clips in the list: $($range4v[2])"
            if ($range4v[2] -eq 2) {
                [UiaWin32Helper]::SendAltKey(0x46) # Alt+F -> one file
                & $hear4v $listener4v 'Fast copy: each part starts at its key frame and may end a few pictures later.'
                $clipIssues4v = @(Test-NoCaptionClipping -RootEl ([System.Windows.Automation.AutomationElement]::FromHandle($dlg4v)) -Walker $walker -ContextLabel 'JoinClips150' -FontSizePt 13.5)
                if ($clipIssues4v.Count -gt 0) { throw "[S4v] Save Clip as one file @ 150% clipping: $($clipIssues4v -join '; ')" }
                [UiaWin32Helper]::SendAltKey(0x50) # Alt+P -> the list
                [UiaWin32Helper]::SendKey(0x23) # End
                [UiaWin32Helper]::SendAltKey(0x26) # Alt+Up
                & $hear4v $listener4v 'Moved up to place 1 of 2'
                $joined4v = (& $listItems4v $dlg4v) -join ' | '
                if ($joined4v -ne '00:08 to 00:09.500, starts at 00:08 | 00:01 to 00:02.500, starts at 00:00') { throw "[S4v] The list to join holds [$joined4v]." }
                [UiaWin32Helper]::SendAltKey(0x4C) # Alt+L -> Save All...
                $file4v = & $waitWindow4v 'Save Clip' $true
                Start-Sleep -Milliseconds 700
                [UiaWin32Helper]::SendKey(0x0D) # Enter -> the name that is offered
                & $waitClosed4v $file4v 'The question for the file' 10
            }
            else {
                [UiaWin32Helper]::SendKey(0x1B) # Esc
            }
        }
        finally {
            $listener4v.Dispose()
        }
        & $waitClosed4v $dlg4v 'Save Clip' 60
        if ($range4v[2] -eq 2) { [void](Wait-StatusBarContains -MainEl $main4v -Substring 'Saved 2 clips as clip_src_clips.mp4' -Context 'S4v joined') }
        [UiaWin32Helper]::SendShiftKey(0x43) # Shift+C
        [void](Wait-StatusBarContains -MainEl $main4v -Substring 'A-B repeat cleared' -Context 'S4v clear after joining')
    }
    $joinedFile4v = Join-Path $s4vMedia 'clip_src_clips.mp4'
    & $ffmpegCmd.Source -v error -xerror -i $joinedFile4v -f null -
    if ($LASTEXITCODE -ne 0) { throw "[S4v] FFmpeg cannot decode the joined clips." }
    $left4v = @(Get-ChildItem -LiteralPath $s4vMedia -File | Where-Object { $_.Name -like '*.tmp.*' } | ForEach-Object Name)
    if ($left4v.Count -gt 0) { throw "[S4v] Left behind: $($left4v -join ', ')" }
    if (& $saveClipItem4v $false) { throw "[S4v] Joined clips are still in the list." }
    Close-Cleanly -Proc $p4v -Hwnd $hwnd4v
    Write-UiaLog "SAVE_CLIPS_150_UIA_OK=True FILES=$names4v LIST='$items4v' JOINED='$joined4v' CLIPPED=0"
    } # session 4v

    # Session 4w: a line of the subtitles, from the keyboard alone at 150% text size
    if (Test-SessionSelected '4w') {
    Write-UiaLog "Starting Session 4w (Find in Subtitles via keyboard at 150% text size)..."
    $s4wProfile = Join-Path $workRoot 's4w_profile'
    $s4wMedia = Join-Path $workRoot 's4w_media'
    New-Item -ItemType Directory -Force -Path $s4wProfile, $s4wMedia | Out-Null
    $s4wEnglish = Join-Path $s4wMedia 'english.txt'
    $s4wGerman = Join-Path $s4wMedia 'german.txt'
    [System.IO.File]::WriteAllText($s4wEnglish, "1`n00:00:02,000 --> 00:00:04,000`nThe boat leaves at dawn`n`n2`n00:00:07,000 --> 00:00:09,000`nThere is no wind`n`n3`n00:00:12,000 --> 00:00:14,000`nTonight we reach the harbour`n`n")
    [System.IO.File]::WriteAllText($s4wGerman, "1`n00:00:02,000 --> 00:00:04,000`nDas Boot legt ab`n`n2`n00:00:12,000 --> 00:00:14,000`nHeute Abend sind wir im Hafen`n`n")
    $s4wSource = Join-Path $s4wMedia 'two_subtitles.mkv'
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i 'testsrc=size=320x240:rate=30:duration=20' -f srt -i $s4wEnglish -f srt -i $s4wGerman -map 0:v -map 1:s -map 2:s -c:v libx264 -preset ultrafast -g 60 -sc_threshold 0 -pix_fmt yuv420p -c:s srt -metadata:s:s:0 language=eng -metadata:s:s:1 language=ger $s4wSource
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4wSource)) { throw "[S4w] Failed to generate test video." }

    $s4wSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; TextSizePercent = 150 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4wProfile 'settings.json'), $s4wSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4wProfile, 'Process')
    $p4w = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4wSource`"" -PassThru
    $spawnedProcs.Add($p4w)
    $hwnd4w = Wait-UntilReady -Proc $p4w -ProfileDir $s4wProfile -TimeoutSeconds 60
    $main4w = Get-MainAutomationElement -Hwnd $hwnd4w -ProcessId $p4w.Id
    Wait-UntilClipPlays -MainEl $main4w -Context 'S4w'
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4w)
    [UiaWin32Helper]::SendCtrlKey(0x50) # Ctrl+P -> pause
    Start-Sleep -Milliseconds 400

    [UiaWin32Helper]::SendCtrlShiftKey(0x4C) # Ctrl+Shift+L
    $dlg4w = [IntPtr]::Zero
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline -and $dlg4w -eq [IntPtr]::Zero) {
        $win = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4w.Id) | Where-Object { $_.Title -eq 'Find in Subtitles' } | Select-Object -First 1
        if ($win) { $dlg4w = $win.Hwnd } else { Start-Sleep -Milliseconds 100 }
    }
    if ($dlg4w -eq [IntPtr]::Zero) { throw "[S4w] Ctrl+Shift+L did not open 'Find in Subtitles' within 15s." }
    [void][UiaWin32Helper]::SetForegroundWindow($dlg4w)
    $dlgEl4w = [System.Windows.Automation.AutomationElement]::FromHandle($dlg4w)
    $lines4w = {
        $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $list = $dlgEl4w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Subtitle lines')),
            (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)))))
        if (-not $list) { return '' }
        return @($list.FindAll([System.Windows.Automation.TreeScope]::Children, $cond) | ForEach-Object { [string]$_.Current.Name }) -join ' | '
    }
    $expectedLines4w = '00:02  The boat leaves at dawn | 00:07  There is no wind | 00:12  Tonight we reach the harbour'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline -and (& $lines4w) -ne $expectedLines4w) { Start-Sleep -Milliseconds 150 }
    if ((& $lines4w) -ne $expectedLines4w) { throw "[S4w] The list holds [$(& $lines4w)]." }

    $heard4w = New-Object System.Collections.Generic.List[string]
    $listener4w = New-Object UiaNotificationListener ($dlg4w)
    $hear4w = {
        param([string]$Expected)
        $deadline = [DateTime]::UtcNow.AddSeconds(8)
        while ([DateTime]::UtcNow -lt $deadline) {
            $new = @($listener4w.DrainMessages())
            foreach ($msg in $new) { $heard4w.Add($msg) }
            if ($new -contains $Expected) { return }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4w] '$Expected' was not announced (heard: $($heard4w -join ' | '))."
    }
    try {
        # The search field has the focus. A word leads to its line, and Enter to its place in the video.
        [UiaWin32Helper]::SendText('HARBOUR')
        & $hear4w 'Lines: 1 of 3 00:12  Tonight we reach the harbour'
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while ([DateTime]::UtcNow -lt $deadline) {
            $clock4w = Get-ElapsedSecondsFromUi -MainEl $main4w
            if ($clock4w.Elapsed -eq 12) { break }
            Start-Sleep -Milliseconds 120
        }
        if ($clock4w.Elapsed -ne 12) { throw "[S4w] Enter did not jump to 00:12 (clock: $($clock4w.Raw))." }
        if (-not [UiaWin32Helper]::IsWindowVisible($dlg4w)) { throw "[S4w] The window closed after the jump." }

        # The other subtitles, with the same word and without it.
        [UiaWin32Helper]::SendAltKey(0x53) # Alt+S -> Subtitles
        [UiaWin32Helper]::SendKey(0x28) # Down
        & $hear4w 'No line has this text.'
        [UiaWin32Helper]::SendAltKey(0x54) # Alt+T -> Search the text
        [UiaWin32Helper]::SendCtrlKey(0x41) # Ctrl+A
        [UiaWin32Helper]::SendText('hafen')
        & $hear4w 'Lines: 1 of 2 00:12  Heute Abend sind wir im Hafen'
        $clipIssues4w = @(Test-NoCaptionClipping -RootEl $dlgEl4w -Walker $walker -ContextLabel 'FindSubtitles150' -FontSizePt 13.5)
        if ($clipIssues4w.Count -gt 0) { throw "[S4w] Find in Subtitles @ 150% clipping: $($clipIssues4w -join '; ')" }
    }
    finally {
        $listener4w.Dispose()
    }
    [UiaWin32Helper]::SendKey(0x1B) # Esc
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline -and [UiaWin32Helper]::IsWindowVisible($dlg4w)) { Start-Sleep -Milliseconds 100 }
    if ([UiaWin32Helper]::IsWindowVisible($dlg4w)) { throw "[S4w] Esc did not close the window." }
    Close-Cleanly -Proc $p4w -Hwnd $hwnd4w
    Write-UiaLog "FIND_SUBTITLES_150_UIA_OK=True CLOCK='$($clock4w.Raw)' ANNOUNCED=$($heard4w.Count) CLIPPED=0"
    } # session 4w

    # Session 4x: the mouse on the video, full screen, its messages and Windows' media controls, at 150% text size
    if (Test-SessionSelected '4x') {
    Write-UiaLog "Starting Session 4x (mouse, full screen and media controls at 150% text size)..."
    $s4xProfile = Join-Path $workRoot 's4x_profile'
    $s4xMedia = Join-Path $workRoot 's4x_media'
    New-Item -ItemType Directory -Force -Path $s4xProfile, $s4xMedia | Out-Null
    $screen4x = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $s4xSource = Join-Path $s4xMedia 'Film for the sofa.mkv'
    # The film has the shape of the screen, so in full screen every row of the screen is film.
    & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i "color=c=0x30B060:s=$([int]($screen4x.Width / 4) * 2)x$([int]($screen4x.Height / 4) * 2):r=30:d=180" -f lavfi -i 'sine=frequency=440:duration=180' -f lavfi -i 'sine=frequency=660:duration=180' -map 0:v -map 1:a -map 2:a -c:v libx264 -preset ultrafast -g 60 -pix_fmt yuv420p -c:a aac -metadata:s:a:0 language=eng -metadata:s:a:1 language=ger $s4xSource
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $s4xSource)) { throw "[S4x] Failed to generate test video." }

    # Windows' media controls as another program sees them.
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $managerType4x = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
    $propertiesType4x = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType = WindowsRuntime]
    $asTask4x = @([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
    $waitFor4x = {
        param($Operation, $Type)
        $task = $asTask4x.MakeGenericMethod($Type).Invoke($null, @($Operation))
        if (-not $task.Wait(10000)) { throw "[S4x] Windows' media controls did not answer." }
        $task.Result
    }
    $manager4x = & $waitFor4x ($managerType4x::RequestAsync()) $managerType4x
    $until4x = {
        param([scriptblock]$Check, [int]$TimeoutMs, [string]$Failure)
        $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (& $Check) { return }
            Start-Sleep -Milliseconds 50
        }
        throw "[S4x] $Failure"
    }

    $s4xSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $false; TextSizePercent = 150; VolumePercent = 50 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4xProfile 'settings.json'), $s4xSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4xProfile, 'Process')
    $p4x = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4xSource`"" -PassThru
    $spawnedProcs.Add($p4x)
    $hwnd4x = Wait-UntilReady -Proc $p4x -ProfileDir $s4xProfile -TimeoutSeconds 60
    $main4x = Get-MainAutomationElement -Hwnd $hwnd4x -ProcessId $p4x.Id
    # Windows lets a program take the front only after an input of its own. No program uses F24.
    [UiaWin32Helper]::SendKey(0x87)
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4x)
    & $until4x { (Get-ElapsedSecondsFromUi -MainEl $main4x).Elapsed -ge 1 } 15000 'The film does not play.'

    $byName4x = {
        param([string]$Name)
        $main4x.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)))
    }
    $isBarShown4x = {
        $bar = & $byName4x 'Playback controls'
        $bar -and -not $bar.Current.IsOffscreen
    }
    $isFullScreen4x = {
        $rect = New-Object UiaWin32Helper+WIN_RECT
        [void][UiaWin32Helper]::GetWindowRect($hwnd4x, [ref]$rect)
        $rect.Left -eq $screen4x.Left -and $rect.Top -eq $screen4x.Top -and $rect.Right -eq $screen4x.Right -and $rect.Bottom -eq $screen4x.Bottom -and -not (& $byName4x 'View')
    }
    $describe4x = {
        $rect = New-Object UiaWin32Helper+WIN_RECT
        [void][UiaWin32Helper]::GetWindowRect($hwnd4x, [ref]$rect)
        $mid = New-Object UiaWin32Helper+WIN_POINT
        $mid.X = $midX4x
        $mid.Y = $midY4x
        $under = [UiaWin32Helper]::WindowFromPoint($mid)
        $view = & $byName4x 'View'
        $viewText = if ($view) { "$($view.Current.ControlType.ProgrammaticName) $($view.Current.BoundingRectangle)" } else { 'none' }
        "window $($rect.Left),$($rect.Top),$($rect.Right),$($rect.Bottom), screen $screen4x, click at $midX4x,$midY4x on window $under, video window $($video4x.Current.NativeWindowHandle), main window $hwnd4x, in front $([UiaWin32Helper]::GetForegroundWindow()), View menu $viewText"
    }
    $filmRows4x = {
        $column = New-Object System.Drawing.Bitmap 1, $screen4x.Height
        try {
            $g = [System.Drawing.Graphics]::FromImage($column)
            try { $g.CopyFromScreen($screen4x.Left + [int]($screen4x.Width / 2), $screen4x.Top, 0, 0, $column.Size) } finally { $g.Dispose() }
            $rows = 0
            for ($y = 0; $y -lt $screen4x.Height; $y++) {
                $c = $column.GetPixel(0, $y)
                if ([Math]::Abs($c.R - 0x30) -lt 24 -and [Math]::Abs($c.G - 0xB0) -lt 24 -and [Math]::Abs($c.B - 0x60) -lt 24) { $rows++ }
            }
            return $rows
        }
        finally { $column.Dispose() }
    }
    $focused4x = {
        try {
            $el = [System.Windows.Automation.AutomationElement]::FocusedElement
            if ($el -and $el.Current.ProcessId -eq $p4x.Id) { return $el }
        }
        catch { }
        return $null
    }
    $heard4x = New-Object System.Collections.Generic.List[string]
    $listener4x = New-Object UiaNotificationListener ($hwnd4x)
    $hear4x = {
        param([string]$Pattern)
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $deadline) {
            $new = @($listener4x.DrainMessages())
            foreach ($msg in $new) { $heard4x.Add($msg) }
            if (@($new -match $Pattern).Count -gt 0) { return }
            Start-Sleep -Milliseconds 50
        }
        throw "[S4x] '$Pattern' was not announced (heard: $($heard4x -join ' | '))."
    }
    try {
        # A double click on the video fills the screen; three seconds later nothing lies on the picture.
        $video4x = & $byName4x 'Video'
        if (-not $video4x) { $video4x = & $byName4x 'Video container' }
        $videoRect4x = $video4x.Current.BoundingRectangle
        $midX4x = [int]($videoRect4x.Left + $videoRect4x.Width / 2)
        $midY4x = [int]($videoRect4x.Top + $videoRect4x.Height / 2)
        [UiaWin32Helper]::SendMouseMove($midX4x, $midY4x)
        Start-Sleep -Milliseconds 200
        [UiaWin32Helper]::SendMouse(0, 0x2, 0x4, 0x2, 0x4)
        try { & $until4x $isFullScreen4x 5000 'A double click on the video did not turn full screen on.' }
        catch { throw "$($_.Exception.Message) ($(& $describe4x))" }
        if (-not (& $isBarShown4x)) { throw "[S4x] The controls are not on the picture after the double click." }
        & $until4x { -not (& $isBarShown4x) } 8000 'The controls did not go away.'
        Start-Sleep -Milliseconds 300
        $rows4x = & $filmRows4x
        if ($rows4x -ne $screen4x.Height) { throw "[S4x] The picture has $rows4x rows of $($screen4x.Height)." }

        # Every message of the picture is announced.
        [UiaWin32Helper]::SendKey(0x26) # Up
        & $hear4x '^Volume 55%$'
        [UiaWin32Helper]::SendKey(0xDD) # ]
        & $hear4x '^Speed: 1[.,]25'
        [UiaWin32Helper]::SendKey(0x48) # H
        & $hear4x '^Subtitle delay: \+50 ms$'
        [UiaWin32Helper]::SendKey(0x4B) # K
        & $hear4x '^Audio delay: \+50 ms$'
        [UiaWin32Helper]::SendKey(0x43) # C
        & $hear4x '^Crop: 16:9$'
        [UiaWin32Helper]::SendKey(0x27) # Right
        & $hear4x '^Jumped to \d'

        # The menu of the video from the keyboard: the first command has the focus, and the other sound track is chosen.
        [UiaWin32Helper]::SendShiftKey(0x79) # Shift+F10
        & $until4x { @(Get-PopupMenuItems -MainHwnd $hwnd4x -ProcessId $p4x.Id -ExcludeHwnds $null | ForEach-Object { $_.Elements } | Where-Object { $_.Current.Name -eq 'Pause' -and $_.Current.HasKeyboardFocus }).Count -eq 1 } 5000 'Shift+F10 did not put the focus on Pause in the menu of the video.'
        [void](Move-ToMenuItem -MainHwnd $hwnd4x -ProcessId $p4x.Id -Pattern '^Audio Track$' -SessionLabel 'S4x')
        [UiaWin32Helper]::SendKey(0x27) # Right
        Start-Sleep -Milliseconds 300
        $track4x = Move-ToMenuItem -MainHwnd $hwnd4x -ProcessId $p4x.Id -Pattern '^Track 2' -SessionLabel 'S4x'
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        & $hear4x '^Audio track selected'
        if (-not (& $isFullScreen4x)) { throw "[S4x] The menu ended full screen." }

        # Five steps of the wheel, as fast as a hand, are 25 percent. When all five come in the same moment, Windows itself
        # now and then loses one, also for a window that only counts them.
        foreach ($step in 1..5) { [UiaWin32Helper]::SendMouse(120, 0x800) }
        & $hear4x '^Volume 80%$'

        # Tab brings the controls, and they stay under the focus.
        & $until4x { -not (& $isBarShown4x) } 8000 'The controls did not go away after the menu.'
        [UiaWin32Helper]::SendKey(0x09) # Tab
        & $until4x $isBarShown4x 3000 'Tab did not show the controls.'
        $first4x = [string](& $focused4x).Current.Name
        if ($first4x -ne 'Previous') { throw "[S4x] Tab came to '$first4x' and not to Previous." }
        Start-Sleep -Milliseconds 4500
        if (-not (& $isBarShown4x)) { throw "[S4x] The controls went away under the focus." }
        [UiaWin32Helper]::SendKey(0x1B) # Esc
        & $until4x { -not (& $isFullScreen4x) -and (& $byName4x 'View') } 5000 'Esc did not leave full screen.'
        if (-not (& $focused4x)) { throw "[S4x] Nothing has the focus after full screen." }

        # Windows shows the video, and its pause takes effect.
        $sessions4x = @($manager4x.GetSessions())
        if ($sessions4x.Count -ne 1) { throw "[S4x] Windows shows $($sessions4x.Count) videos in its media controls." }
        $title4x = (& $waitFor4x ($sessions4x[0].TryGetMediaPropertiesAsync()) $propertiesType4x).Title
        if ($title4x -ne 'Film for the sofa.mkv') { throw "[S4x] Windows shows the title '$title4x'." }
        [void](& $waitFor4x ($sessions4x[0].TryPauseAsync()) ([bool]))
        & $until4x { & $byName4x 'Play' } 3000 'The pause of Windows did nothing.'

        # The setting, from the keyboard: the entry goes, and it is still off after a restart.
        [UiaWin32Helper]::SendAltKey(0x56) # Alt+V
        [void](Move-ToMenuItem -MainHwnd $hwnd4x -ProcessId $p4x.Id -Pattern '^Show in Windows Media Controls$' -SessionLabel 'S4x')
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        & $until4x { @($manager4x.GetSessions()).Count -eq 0 } 5000 'The entry stays in the media controls of Windows.'
    }
    finally {
        $listener4x.Dispose()
    }
    Close-Cleanly -Proc $p4x -Hwnd $hwnd4x
    $p4x2 = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4xSource`"" -PassThru
    $spawnedProcs.Add($p4x2)
    $hwnd4x = Wait-UntilReady -Proc $p4x2 -ProfileDir $s4xProfile -TimeoutSeconds 60 -MinReadyCount 2
    $main4x = Get-MainAutomationElement -Hwnd $hwnd4x -ProcessId $p4x2.Id
    & $until4x { (Get-ElapsedSecondsFromUi -MainEl $main4x).Elapsed -ge 1 } 15000 'The film does not play after the restart.'
    if (@($manager4x.GetSessions()).Count -ne 0) { throw "[S4x] The entry is back in the media controls of Windows after a restart." }
    Close-Cleanly -Proc $p4x2 -Hwnd $hwnd4x
    Write-UiaLog "SOFA_150_UIA_OK=True SCREEN=$($screen4x.Width)x$($screen4x.Height) FILM_ROWS=$rows4x TRACK='$track4x' TITLE='$title4x' ANNOUNCED=$($heard4x.Count)"
    } # session 4x

    # Session 4y: what was seen in the list, and the size of subtitles, at 150% text size
    if (Test-SessionSelected '4y') {
    Write-UiaLog "Starting Session 4y (what was seen and subtitle size at 150% text size)..."
    $s4yProfile = Join-Path $workRoot 's4y_profile'
    $s4yMedia = Join-Path $workRoot 's4y_media'
    New-Item -ItemType Directory -Force -Path $s4yProfile, $s4yMedia | Out-Null
    $s4yShort = Join-Path $s4yMedia 'Short film.mkv'
    $s4yLong = Join-Path $s4yMedia 'Long film.mkv'
    foreach ($clip4y in @(@($s4yShort, 7), @($s4yLong, 100))) {
        & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i "testsrc=size=640x360:rate=10:duration=$($clip4y[1])" -c:v libx264 -preset ultrafast -g 10 -pix_fmt yuv420p $clip4y[0]
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $clip4y[0])) { throw "[S4y] Failed to generate test video." }
    }
    $s4ySettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $true; TextSizePercent = 150; VolumePercent = 50 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4yProfile 'settings.json'), $s4ySettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4yProfile, 'Process')
    $p4y = Start-Process -FilePath $resolvedExe -ArgumentList "`"$s4yShort`" `"$s4yLong`"" -PassThru
    $spawnedProcs.Add($p4y)
    $hwnd4y = Wait-UntilReady -Proc $p4y -ProfileDir $s4yProfile -TimeoutSeconds 60
    $main4y = Get-MainAutomationElement -Hwnd $hwnd4y -ProcessId $p4y.Id
    # Windows lets a program take the front only after an input of its own. No program uses F24.
    [UiaWin32Helper]::SendKey(0x87)
    [void][UiaWin32Helper]::SetForegroundWindow($hwnd4y)
    $byName4y = {
        param([string]$Name, $Root = $main4y)
        $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)))
    }
    # What the rows say to a screen reader: the first word of the name, and the cell about what was seen.
    $rows4y = {
        $isRow = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $rows = @{}
        foreach ($row in (& $byName4y 'Playlist').FindAll([System.Windows.Automation.TreeScope]::Descendants, $isRow)) {
            $cells = @($row.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { [string]$_.Current.Name })
            $rows[([string]$row.Current.Name -split ' ')[0]] = [string]($cells | Where-Object { $_ -match '^(New|Seen|Half seen, \d+%)$' } | Select-Object -First 1)
        }
        return $rows
    }
    $until4y = {
        param([scriptblock]$Check, [int]$TimeoutMs, [string]$Failure)
        $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (& $Check) { return }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4y] $Failure (rows: $((& $rows4y) | ConvertTo-Json -Compress))"
    }
    $heard4y = New-Object System.Collections.Generic.List[string]
    $listener4y = New-Object UiaNotificationListener ($hwnd4y)
    $hear4y = {
        param([string]$Pattern)
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while ([DateTime]::UtcNow -lt $deadline) {
            $new = @($listener4y.DrainMessages())
            foreach ($msg in $new) { $heard4y.Add($msg) }
            if (@($new -match $Pattern).Count -gt 0) { return }
            Start-Sleep -Milliseconds 50
        }
        throw "[S4y] '$Pattern' was not announced (heard: $($heard4y -join ' | '))."
    }
    try {
        # The short film plays to its end, and the long one after it.
        & $until4y { (& $rows4y)['Short'] -eq 'Seen' } 40000 'The short film is not seen.'
        & $until4y { (& $rows4y)['Long'] -match '^Half seen, \d+%$' } 40000 'The long film is not half seen.'

        # Both are marked from the keyboard, and it is taken back.
        (& $byName4y 'Playlist').SetFocus()
        Start-Sleep -Milliseconds 200
        [UiaWin32Helper]::SendKey(0x24) # Home
        [UiaWin32Helper]::SendShiftKey(0x23) # Shift+End
        Start-Sleep -Milliseconds 200
        [UiaWin32Helper]::SendShiftKey(0x79) # Shift+F10
        [void](Move-ToMenuItem -MainHwnd $hwnd4y -ProcessId $p4y.Id -Pattern '^Mark as Seen$' -SessionLabel 'S4y')
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        & $hear4y '^Marked 2 videos as seen\.$'
        Start-Sleep -Milliseconds 3000
        $marked4y = & $rows4y
        if ($marked4y['Short'] -ne 'Seen' -or $marked4y['Long'] -ne 'Seen') { throw "[S4y] After the mark: $($marked4y | ConvertTo-Json -Compress)." }
        [UiaWin32Helper]::SendCtrlKey(0x5A) # Ctrl+Z
        & $hear4y '^Took back the marks of 2 videos\.$'
        & $until4y { (& $rows4y)['Long'] -match '^Half seen, \d+%$' } 5000 'The mark was not taken back.'

        # The filter shows only what is half seen.
        $filter4y = & $byName4y 'Playlist metadata filter'
        $filter4y.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('seen:half')
        & $until4y { $rows = & $rows4y; $rows.Count -eq 1 -and $rows.ContainsKey('Long') } 8000 'The filter seen:half shows other rows.'
        $filter4y.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
        & $until4y { (& $rows4y).Count -eq 2 } 8000 'The filter is still there.'

        # The size of the subtitles from the keyboard. The video goes on from its place.
        $before4y = (Get-ElapsedSecondsFromUi -MainEl $main4y).Elapsed
        (& $byName4y 'Playlist').SetFocus()
        [UiaWin32Helper]::SendCtrlKey(0x45) # Ctrl+E
        $dialog4y = $null
        & $until4y {
            $script:window4y = [UiaWin32Helper]::GetVisibleWindowsForProcess($p4y.Id) | Where-Object { $_.Title -eq 'Picture & Sound' } | Select-Object -First 1
            $null -ne $script:window4y
        } 10000 'Ctrl+E did not open Picture & Sound.'
        $dialog4y = [System.Windows.Automation.AutomationElement]::FromHandle($script:window4y.Hwnd)
        $clipped4y = @(Test-NoCaptionClipping -RootEl $dialog4y -Walker $walker -ContextLabel 'PicSound150' -FontSizePt 13.5)
        if ($clipped4y.Count -gt 0) { throw "[S4y] Texts do not fit: $($clipped4y -join '; ')." }
        $size4y = & $byName4y 'Subtitle size, in steps of 10 percent' $dialog4y
        if ($size4y.Current.HelpText -notmatch 'ASS' -or $size4y.Current.HelpText -notmatch 'DVD') { throw "[S4y] The slider does not say which subtitles do not follow: '$($size4y.Current.HelpText)'." }
        $size4y.SetFocus()
        for ($i = 0; $i -lt 10; $i++) { [UiaWin32Helper]::SendKey(0x27); Start-Sleep -Milliseconds 40 } # Right
        & $until4y { & $byName4y '200%' $dialog4y } 3000 'Ten steps to the right are not 200%.'
        [UiaWin32Helper]::SendKey(0x1B) # Esc
        & $until4y { -not [UiaWin32Helper]::GetVisibleWindowsForProcess($p4y.Id).Where({ $_.Title -eq 'Picture & Sound' }) } 5000 'Esc did not close Picture & Sound.'
        Start-Sleep -Milliseconds 2500
        & $until4y { (Get-ElapsedSecondsFromUi -MainEl $main4y).Elapsed -gt $before4y } 15000 'The video did not go on from its place.'
        $after4y = (Get-ElapsedSecondsFromUi -MainEl $main4y).Elapsed
        if ($after4y -gt $before4y + 30) { throw "[S4y] The video went on at $after4y s and not after $before4y s." }
    }
    finally {
        $listener4y.Dispose()
    }
    Close-Cleanly -Proc $p4y -Hwnd $hwnd4y
    $saved4y = Get-Content -LiteralPath (Join-Path $s4yProfile 'settings.json') -Raw | ConvertFrom-Json
    if ($saved4y.Subtitles.SizePercent -ne 200) { throw "[S4y] The size was not saved: $($saved4y.Subtitles | ConvertTo-Json -Compress)." }

    # A restart shows the same.
    $p4y2 = Start-Process -FilePath $resolvedExe -PassThru
    $spawnedProcs.Add($p4y2)
    $hwnd4y = Wait-UntilReady -Proc $p4y2 -ProfileDir $s4yProfile -TimeoutSeconds 60 -MinReadyCount 2
    $main4y = Get-MainAutomationElement -Hwnd $hwnd4y -ProcessId $p4y2.Id
    & $until4y { $rows = & $rows4y; $rows['Short'] -eq 'Seen' -and $rows['Long'] -match '^Half seen, \d+%$' } 15000 'The rows changed with the restart.'
    $last4y = & $rows4y
    Close-Cleanly -Proc $p4y2 -Hwnd $hwnd4y
    Write-UiaLog "SEEN_150_UIA_OK=True ROWS=$($last4y | ConvertTo-Json -Compress) ANNOUNCED=$($heard4y.Count) PLACE=$before4y->$after4y"
    } # session 4y

    # Session 4z: an evening with the keyboard alone at 150% text size: go on with a video, stop after it, choose the sound device, and order the list
    if (Test-SessionSelected '4z') {
    Write-UiaLog "Starting Session 4z (continue, stop after, sound device, and own order at 150% text size)..."
    $s4zProfile = Join-Path $workRoot 's4z_profile'
    $s4zMedia = Join-Path $workRoot 's4z_media'
    New-Item -ItemType Directory -Force -Path $s4zProfile, $s4zMedia | Out-Null
    $s4zFiles = @('First film.mkv', 'Second film.mkv', 'Third film.mkv' | ForEach-Object { Join-Path $s4zMedia $_ })
    foreach ($clip4z in $s4zFiles) {
        & $ffmpegCmd.Source -y -hide_banner -loglevel error -f lavfi -i "testsrc=size=640x360:rate=10:duration=100" -f lavfi -i "sine=frequency=440:duration=100" -c:v libx264 -preset ultrafast -g 10 -pix_fmt yuv420p -c:a aac $clip4z
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $clip4z)) { throw "[S4z] Failed to generate test video." }
    }
    $s4zSettings = @{ SettingsVersion = '11'; PlayOnAdd = $true; ResumePlayback = $true; TextSizePercent = 150; VolumePercent = 50 } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $s4zProfile 'settings.json'), $s4zSettings, (New-Object System.Text.UTF8Encoding($false)))
    [Environment]::SetEnvironmentVariable('MEDIAPLAYER_DATA_DIR', $s4zProfile, 'Process')
    $heard4z = New-Object System.Collections.Generic.List[string]
    $start4z = {
        param([string[]]$Files, [int]$Number)
        $start = @{ FilePath = $resolvedExe; PassThru = $true }
        if ($Files) { $start.ArgumentList = @($Files | ForEach-Object { "`"$_`"" }) }
        $script:p4z = Start-Process @start
        $spawnedProcs.Add($script:p4z)
        $script:hwnd4z = Wait-UntilReady -Proc $script:p4z -ProfileDir $s4zProfile -TimeoutSeconds 60 -MinReadyCount $Number
        $script:main4z = Get-MainAutomationElement -Hwnd $script:hwnd4z -ProcessId $script:p4z.Id
        # Windows lets a program take the front only after an input of its own. No program uses F24.
        [UiaWin32Helper]::SendKey(0x87)
        [void][UiaWin32Helper]::SetForegroundWindow($script:hwnd4z)
        $script:listener4z = New-Object UiaNotificationListener ($script:hwnd4z)
    }
    $stop4z = {
        $script:listener4z.Dispose()
        $script:listener4z = $null
        Close-Cleanly -Proc $script:p4z -Hwnd $script:hwnd4z
    }
    $until4z = {
        param([scriptblock]$Check, [int]$TimeoutMs, [string]$Failure)
        $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (& $Check) { return }
            Start-Sleep -Milliseconds 100
        }
        throw "[S4z] $Failure (place $(& $place4z) s, heard: $($heard4z -join ' | '))"
    }
    $hear4z = {
        param([string]$Pattern, [int]$TimeoutMs = 5000)
        $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
        while ([DateTime]::UtcNow -lt $deadline) {
            $new = @($script:listener4z.DrainMessages())
            foreach ($msg in $new) { $heard4z.Add($msg) }
            if (@($new -match $Pattern).Count -gt 0) { return }
            Start-Sleep -Milliseconds 50
        }
        throw "[S4z] '$Pattern' was not announced (heard: $($heard4z -join ' | '))."
    }
    $place4z = { (Get-ElapsedSecondsFromUi -MainEl $script:main4z).Elapsed }
    $list4z = {
        $script:main4z.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playlist')))
    }
    $order4z = {
        $isRow = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $rows = @((& $list4z).FindAll([System.Windows.Automation.TreeScope]::Descendants, $isRow) | ForEach-Object { ([string]$_.Current.Name -split ' ')[0] })
        return ($rows -join ',')
    }
    $shows4z = {
        param([string]$Text)
        $all = $script:main4z.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        return @($all | Where-Object { ([string]$_.Current.Name).Contains($Text) }).Count -gt 0
    }
    # A command of the Playback menu and then one of its submenu, each reached with the arrow keys.
    $choose4z = {
        param([string]$Menu, [string]$Item)
        [UiaWin32Helper]::SendAltKey(0x50) # Alt+P
        [void](Move-ToMenuItem -MainHwnd $script:hwnd4z -ProcessId $script:p4z.Id -Pattern $Menu -SessionLabel 'S4z')
        [UiaWin32Helper]::SendKey(0x27) # Right
        [void](Move-ToMenuItem -MainHwnd $script:hwnd4z -ProcessId $script:p4z.Id -Pattern $Item -SessionLabel 'S4z')
        [UiaWin32Helper]::SendKey(0x0D) # Enter
    }
    try {
        # The second film is watched for a while, and the evening ends.
        & $start4z $s4zFiles 1
        & $until4z { (& $order4z) -eq 'First,Second,Third' } 15000 'The list is not complete.'
        & $until4z { (& $place4z) -ge 7 } 30000 'The first film does not play.'
        [UiaWin32Helper]::SendCtrlKey(0x4E) # Ctrl+N
        & $until4z { & $shows4z 'Playing: Second film' } 15000 'Ctrl+N did not go to the second film.'
        & $until4z { $now = & $place4z; $now -ge 12 -and $now -lt 60 } 40000 'The second film does not play.'
        & $stop4z
        $saved4z = [int](Invoke-SqliteQueryJson -DbPath (Join-Path $s4zProfile 'playlist.db') -PythonCode "import os, sqlite3; c=sqlite3.connect(os.environ['UIA_DB_PATH']); print(c.execute('SELECT PositionMs FROM PlaybackPositions WHERE FilePath LIKE ?', ('%Second film.mkv',)).fetchone()[0])")

        # The next evening: one key goes on with it at its place.
        & $start4z @() 2
        [UiaWin32Helper]::SendCtrlKey(0x52) # Ctrl+R
        & $until4z { & $shows4z 'Resuming Second film.mkv at 00:' } 15000 'Ctrl+R did not go on with the second film.'
        & $until4z { (& $place4z) * 1000 -ge $saved4z - 1000 } 15000 "The film did not go on at $saved4z ms."
        $place4zBack = & $place4z
        if ($place4zBack * 1000 -gt $saved4z + 8000) { throw "[S4z] The film went on at $place4zBack s and not at $saved4z ms." }

        # No sound device is needed for this choice.
        & $choose4z '^Sound Device$' "^Windows' Default Device$"
        & $hear4z "^Sound device: Windows' Default Device$"

        # It stops after this film, and the third one does not begin.
        & $choose4z '^Stop After$' '^This Video$'
        & $hear4z '^Playback stops after this video$'
        & $until4z { & $shows4z 'Stops after this video' } 5000 'The status bar does not say that it stops.'
        $clipped4z = @(Test-NoCaptionClipping -RootEl $script:main4z -Walker $walker -ContextLabel 'Main150' -FontSizePt 13.5)
        if ($clipped4z.Count -gt 0) { throw "[S4z] Texts do not fit: $($clipped4z -join '; ')." }
        (& $list4z).SetFocus()
        while ((& $place4z) -lt 60) { [UiaWin32Helper]::SendShiftKey(0x27); Start-Sleep -Milliseconds 1200 } # Shift+Right
        & $hear4z '^Stopped after Second film\.mkv$' 60000
        Start-Sleep -Milliseconds 2000
        if (& $shows4z 'Stops after this video') { throw '[S4z] The status bar still says that it stops.' }
        if (& $shows4z 'Playing: Third') { throw '[S4z] The third film began.' }

        # The order of the list.
        (& $list4z).SetFocus()
        Start-Sleep -Milliseconds 200
        [UiaWin32Helper]::SendKey(0x24) # Home
        Start-Sleep -Milliseconds 200
        [UiaWin32Helper]::SendAltKey(0x28) # Alt+Down
        & $hear4z '^First film\.mkv is now number 2 of 3\.$'
        & $until4z { (& $order4z) -eq 'Second,First,Third' } 5000 'The row did not move.'
        [UiaWin32Helper]::SendAltKey(0x28)
        & $hear4z '^First film\.mkv is now number 3 of 3\.$'
        [UiaWin32Helper]::SendCtrlKey(0x5A) # Ctrl+Z
        & $hear4z '^Took back the move of 1 video\.$'
        & $until4z { (& $order4z) -eq 'Second,First,Third' } 5000 'The move was not taken back.'
        [UiaWin32Helper]::SendCtrlKey(0x59) # Ctrl+Y
        & $hear4z '^Moved 1 video again\.$'
        & $until4z { (& $order4z) -eq 'Second,Third,First' } 5000 'The move was not repeated.'
        & $stop4z

        # The list keeps this order. After the film that was seen to its end comes the next one in it.
        & $start4z @() 3
        & $until4z { (& $order4z) -eq 'Second,Third,First' } 15000 'The order changed with the restart.'
        [UiaWin32Helper]::SendCtrlKey(0x52) # Ctrl+R
        & $until4z { & $shows4z 'Playing: Third film' } 15000 'Ctrl+R did not go to the third film.'
        & $until4z { (& $place4z) -ge 7 } 30000 'The third film does not play.'
        & $stop4z

        # Its file is gone: the program says so and offers the film that was watched before it.
        Remove-Item -LiteralPath $s4zFiles[2]
        & $start4z @() 4
        [UiaWin32Helper]::SendCtrlKey(0x52) # Ctrl+R
        & $until4z {
            $script:question4z = [UiaWin32Helper]::GetVisibleWindowsForProcess($script:p4z.Id) | Where-Object { $_.Title -eq 'Continue Watching' } | Select-Object -First 1
            $null -ne $script:question4z
        } 15000 'The program does not ask about another film.'
        $texts4z = @([System.Windows.Automation.AutomationElement]::FromHandle($script:question4z.Hwnd).FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { [string]$_.Current.Name })
        foreach ($text4z in 'Third film.mkv is not there', 'Do you want to go on with First film.mkv instead?', 'Go On') {
            if (-not ($texts4z -match [regex]::Escape($text4z))) { throw "[S4z] The question does not say '$text4z': $($texts4z -join ' | ')." }
        }
        [UiaWin32Helper]::SendKey(0x0D) # Enter
        & $until4z { & $shows4z 'Resuming First film' } 15000 'The first film did not go on.'
        $order4zLast = & $order4z
        & $stop4z
    }
    finally {
        if ($script:listener4z) { $script:listener4z.Dispose() }
    }
    Write-UiaLog "EVENING_150_UIA_OK=True PLACE_MS=$saved4z->$([int]($place4zBack * 1000)) ORDER=$order4zLast ANNOUNCED=$($heard4z.Count)"
    } # session 4z

    if ($OnlySession) {
        if (-not $script:selectedSessionRan) { throw "There is no session '$OnlySession'." }
        Write-UiaLog "SESSION$($OnlySession.ToUpperInvariant())_ONLY_PASS=True"
        return
    }
    if (-not [string]::IsNullOrWhiteSpace($PseudoLocaleExePath)) {
        Invoke-PseudoLocaleSession -PseudoExe $PseudoLocaleExePath -WorkRoot $workRoot -InteractiveTypes $interactiveTypes -Walker $walker -SpawnedProcs $spawnedProcs -SampleVideoPath $sampleVideo
    }
    Write-UiaLog "ALL_UIA_CHECKS_PASSED=True"
}
catch {
    Write-UiaLog "ERROR: $($_.Exception.Message)"
    if ($_.ScriptStackTrace) {
        Write-UiaLog "STACK:`n$($_.ScriptStackTrace)"
    }
    try {
        if ($workRoot -and (Test-Path $workRoot)) {
            Get-ChildItem -Path $workRoot -Filter 'app.log' -Recurse -ErrorAction SilentlyContinue | ForEach-Object {
                Write-UiaLog "--- tail of $($_.FullName) ---"
                $tail = Get-Content -Path $_.FullName -Tail 30 -ErrorAction SilentlyContinue
                foreach ($line in $tail) { Write-UiaLog "  $line" }
            }
        }
    } catch { }
    throw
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
