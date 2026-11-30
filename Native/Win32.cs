using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GhostStage.Native;

internal static class Win32
{
    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;

    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOP = new(0);
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_APPWINDOW = 0x00040000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint PW_RENDERFULLCONTENT = 0x00000002;

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    public const int WM_HOTKEY = 0x0312;
    public const uint BM_CLICK = 0x00F5;
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_KEYUP = 0x0101;
    public const uint WM_CHAR = 0x0102;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_LBUTTONDBLCLK = 0x0203;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;
    public const uint WM_MOUSEWHEEL = 0x020A;
    public const int MK_LBUTTON = 0x0001;
    public const int MK_RBUTTON = 0x0002;
    public const uint CWP_SKIPINVISIBLE = 0x0001;
    public const uint CWP_SKIPDISABLED = 0x0002;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_NOREPEAT = 0x4000;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    public struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    public static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static long GetUserIdleMilliseconds()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii)) return 0;
        uint now = unchecked((uint)Environment.TickCount);
        return unchecked(now - lii.dwTime);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    public static bool TryGetNativeWindowRect(IntPtr hwnd, out RECT rect)
    {
        rect = default;
        var context = GetWindowDpiAwarenessContext(hwnd);
        if (context == IntPtr.Zero) return false;
        var previous = SetThreadDpiAwarenessContext(context);
        if (previous == IntPtr.Zero) return false;
        try { return GetWindowRect(hwnd, out rect); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    public static POINT ToNativeWindowPoint(IntPtr hwnd, POINT point)
    {
        if (!GetWindowRect(hwnd, out var physical) || physical.Width <= 0 || physical.Height <= 0 ||
            !TryGetNativeWindowRect(hwnd, out var native) || native.Width <= 0 || native.Height <= 0)
            return point;
        return new POINT
        {
            X = (int)Math.Round(point.X * (double)native.Width / physical.Width),
            Y = (int)Math.Round(point.Y * (double)native.Height / physical.Height)
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    public static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    public static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT pt, uint uFlags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public static IntPtr MakeLParam(int loWord, int hiWord) =>
        new(((hiWord & 0xFFFF) << 16) | (loWord & 0xFFFF));

    public static IntPtr MakeWParam(int loWord, int hiWord) =>
        new(((hiWord & 0xFFFF) << 16) | (loWord & 0xFFFF));

    /// <summary>
    /// Walks down nested child windows to find the deepest visible child HWND at a screen coordinate.
    /// </summary>
    public static (IntPtr targetHwnd, POINT clientPt) ResolveDeepestChildAtScreenPoint(IntPtr rootHwnd, int screenX, int screenY)
    {
        IntPtr current = rootHwnd;
        for (int depth = 0; depth < 12; depth++)
        {
            var pt = new POINT { X = screenX, Y = screenY };
            if (!ScreenToClient(current, ref pt)) break;
            IntPtr child = ChildWindowFromPointEx(current, pt, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED);
            if (child == IntPtr.Zero || child == current) break;
            current = child;
        }

        var finalPt = new POINT { X = screenX, Y = screenY };
        ScreenToClient(current, ref finalPt);

        // Guard against Windows cross-DPI ScreenToClient virtualization drift on DPI-unaware apps
        if (current == rootHwnd && GetWindowRect(rootHwnd, out var wRect) && GetClientRect(rootHwnd, out var cRect) && cRect.Width > 0 && cRect.Height > 0)
        {
            if (finalPt.X < 0 || finalPt.X > cRect.Width || finalPt.Y < 0 || finalPt.Y > cRect.Height)
            {
                double scaleX = (double)cRect.Width / Math.Max(1, wRect.Width - 16);
                double scaleY = scaleX;
                int borderX = Math.Max(0, (int)Math.Round((wRect.Width - (cRect.Width / scaleX)) / 2.0));
                int titleH = Math.Max(0, wRect.Height - (int)Math.Round(cRect.Height / scaleY) - borderX);
                finalPt.X = Math.Clamp((int)Math.Round((screenX - wRect.Left - borderX) * scaleX), 0, cRect.Width - 1);
                finalPt.Y = Math.Clamp((int)Math.Round((screenY - wRect.Top - titleH) * scaleY), 0, cRect.Height - 1);
            }
        }

        return (current, finalPt);
    }

    public static string GetWindowTitle(IntPtr hWnd)
    {
        int len = GetWindowTextLength(hWnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetWindowClassName(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        _ = GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static (uint pid, string processName) GetProcessInfo(IntPtr hWnd)
    {
        _ = GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == 0) return (0, string.Empty);
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return (pid, proc.ProcessName);
        }
        catch
        {
            return (pid, string.Empty);
        }
    }

    public static bool ForceRestoreForeground(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd)) return false;

        var currentFg = GetForegroundWindow();
        if (currentFg == targetHwnd) return true;

        uint fgThread = GetWindowThreadProcessId(currentFg, out _);
        uint targetThread = GetWindowThreadProcessId(targetHwnd, out _);
        uint myThread = GetCurrentThreadId();

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != myThread)
                attachedFg = AttachThreadInput(myThread, fgThread, true);
            if (targetThread != 0 && targetThread != myThread && targetThread != fgThread)
                attachedTarget = AttachThreadInput(myThread, targetThread, true);

            return SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(myThread, targetThread, false);
            if (attachedFg) AttachThreadInput(myThread, fgThread, false);
        }
    }
}
