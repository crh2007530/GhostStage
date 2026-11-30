using System.Collections.Concurrent;
using System.Drawing.Imaging;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed class StageManager : IDisposable
{
    private readonly ConcurrentDictionary<IntPtr, StagedWindow> _staged = new();
    private readonly ConcurrentDictionary<IntPtr, DateTime> _recalling = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    private IntPtr _fgHook = IntPtr.Zero;
    private IntPtr _minHook = IntPtr.Zero;
    private Win32.WinEventDelegate? _winEventDelegate;

    private IntPtr _lastUserForeground = IntPtr.Zero;
    private long _totalBlockedFocusSteals;
    private long _totalPreventedMinimizes;
    private int _stageSlotCounter;

    public bool FirewallEnabled { get; set; } = true;
    public bool PanicLocked { get; private set; }
    public long TotalBlockedFocusSteals => Interlocked.Read(ref _totalBlockedFocusSteals);
    public long TotalPreventedMinimizes => Interlocked.Read(ref _totalPreventedMinimizes);
    public IntPtr LastUserForeground => _lastUserForeground;
    public int MonitorCount => Screen.AllScreens.Length;
    public bool HasSecondaryMonitor => Screen.AllScreens.Any(s => !s.Primary);

    public void TriggerPanicStop()
    {
        PanicLocked = true;
        RecallAll();
        ActivityLog.Record("Panic", "emergency_stop", true, "Emergency stop triggered! All staged windows recalled & background actions locked.");
        StateChanged?.Invoke();
    }

    public void ClearPanicLock()
    {
        PanicLocked = false;
        ActivityLog.Record("Panic", "unlock", true, "Emergency lock cleared. GhostStage ready.");
        StateChanged?.Invoke();
    }

    public event Action? StateChanged;
    public event Action<string>? LogEvent;

    public void StartHooks()
    {
        if (_fgHook != IntPtr.Zero) return;

        var currentFg = Win32.GetForegroundWindow();
        if (IsEligibleUserForeground(currentFg))
        {
            _lastUserForeground = currentFg;
        }

        _winEventDelegate = OnWinEvent;
        _fgHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_FOREGROUND,
            Win32.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);

        _minHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MINIMIZESTART,
            Win32.EVENT_SYSTEM_MINIMIZESTART,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);

        Log("Focus firewall & anti-minimize hooks started.");
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero || idObject != 0) return;

        if (eventType == Win32.EVENT_SYSTEM_FOREGROUND)
        {
            if (_staged.TryGetValue(hwnd, out var staged))
            {
                if (_recalling.ContainsKey(hwnd)) return;

                if (FirewallEnabled)
                {
                    staged.BlockedFocusSteals++;
                    Interlocked.Increment(ref _totalBlockedFocusSteals);

                    // Push staged window back to bottom and keep it off-screen
                    Win32.SetWindowPos(
                        hwnd,
                        Win32.HWND_BOTTOM,
                        staged.StagedPosition.X,
                        staged.StagedPosition.Y,
                        0,
                        0,
                        Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

                    if (_lastUserForeground != IntPtr.Zero &&
                        _lastUserForeground != hwnd &&
                        Win32.IsWindow(_lastUserForeground) &&
                        !_staged.ContainsKey(_lastUserForeground))
                    {
                        Win32.ForceRestoreForeground(_lastUserForeground);
                    }

                    Log($"[Firewall] Blocked focus steal from staged window '{staged.Title}' (0x{hwnd.ToInt64():X}).");
                    StateChanged?.Invoke();
                }
            }
            else if (IsEligibleUserForeground(hwnd))
            {
                _lastUserForeground = hwnd;
            }
        }
        else if (eventType == Win32.EVENT_SYSTEM_MINIMIZESTART)
        {
            if (_staged.TryGetValue(hwnd, out var staged))
            {
                staged.PreventedMinimizes++;
                Interlocked.Increment(ref _totalPreventedMinimizes);

                // Prevent minimize black-screen by restoring without activation in the offscreen stage
                Win32.ShowWindow(hwnd, Win32.SW_SHOWNOACTIVATE);
                Win32.SetWindowPos(
                    hwnd,
                    Win32.HWND_BOTTOM,
                    staged.StagedPosition.X,
                    staged.StagedPosition.Y,
                    0,
                    0,
                    Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

                Log($"[Anti-BlackScreen] Prevented minimize of staged window '{staged.Title}'.");
                StateChanged?.Invoke();
            }
        }
    }

    private bool IsEligibleUserForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return false;
        var (pid, _) = Win32.GetProcessInfo(hwnd);
        if (pid == 0 || pid == _ownPid) return false;
        var cls = Win32.GetWindowClassName(hwnd);
        if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW") return false;
        return true;
    }

    public List<WindowSummary> ListDesktopWindows()
    {
        PruneDeadWindows();
        var result = new List<WindowSummary>();

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;

            var title = Win32.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            var (pid, procName) = Win32.GetProcessInfo(hwnd);
            if (pid == 0 || pid == _ownPid) return true;

            var cls = Win32.GetWindowClassName(hwnd);
            if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                return true;

            Win32.GetWindowRect(hwnd, out var rect);
            if (rect.Width < 50 || rect.Height < 50) return true;

            result.Add(new WindowSummary(
                hwnd.ToInt64(),
                title,
                procName,
                pid,
                _staged.ContainsKey(hwnd),
                Win32.IsIconic(hwnd),
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height));

            return true;
        }, IntPtr.Zero);

        return result;
    }

    public List<StagedWindow> ListStagedWindows()
    {
        PruneDeadWindows();
        foreach (var item in _staged.Values)
        {
            var latestTitle = Win32.GetWindowTitle(item.Hwnd);
            if (!string.IsNullOrWhiteSpace(latestTitle))
                item.Title = latestTitle;
        }
        return _staged.Values.OrderBy(x => x.StagedAtUtc).ToList();
    }

    public (bool ok, string message, StagedWindow? window) StageWindow(IntPtr hwnd, bool showHidden = false)
    {
        PruneDeadWindows();
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return (false, "Invalid window handle.", null);

        if (_staged.TryGetValue(hwnd, out var existing))
        {
            if (showHidden && !Win32.IsWindowVisible(hwnd) && !Win32.SetWindowPos(
                hwnd, Win32.HWND_BOTTOM, existing.StagedPosition.X, existing.StagedPosition.Y,
                0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW))
                return (false, "Could not re-show the managed window on the background stage.", existing);
            return (true, "Window is already staged.", existing);
        }

        var (pid, procName) = Win32.GetProcessInfo(hwnd);
        if (pid == _ownPid)
            return (false, "Cannot stage GhostStage itself.", null);

        var cls = Win32.GetWindowClassName(hwnd);
        if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW")
            return (false, "Cannot stage Windows shell desktop/taskbar.", null);

        var currentFg = Win32.GetForegroundWindow();
        if (currentFg != hwnd && IsEligibleUserForeground(currentFg))
            _lastUserForeground = currentFg;

        // If minimized, restore without activation first so we get real bounds & live rendering
        if (Win32.IsIconic(hwnd))
        {
            Win32.ShowWindow(hwnd, Win32.SW_SHOWNOACTIVATE);
            Thread.Sleep(50);
        }

        if (!Win32.GetWindowRect(hwnd, out var origRect))
            return (false, "Failed to read window rect.", null);

        var origExStyle = Win32.GetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE);
        var title = Win32.GetWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title)) title = $"{procName} (0x{hwnd.ToInt64():X})";

        // Prefer a secondary / virtual monitor if available so strict apps never see IsOffscreen=true;
        // otherwise fall back cleanly beyond the right edge of the virtual desktop.
        int slot = Interlocked.Increment(ref _stageSlotCounter) % 8;
        var secondaryScreen = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
        int stageX;
        int stageY;
        string stageArea;
        if (secondaryScreen is not null)
        {
            stageX = secondaryScreen.WorkingArea.Left + 24 + (slot * 30);
            stageY = secondaryScreen.WorkingArea.Top + 24 + (slot * 30);
            stageArea = $"secondary-monitor({secondaryScreen.DeviceName})";
        }
        else
        {
            var vs = SystemInformation.VirtualScreen;
            stageX = vs.Right + 160 + (slot * 40);
            stageY = vs.Top + 80 + (slot * 40);
            stageArea = "offscreen-stage";
        }

        // Hide from Alt+Tab while keeping it rendered on desktop composition
        long newExStyle = (origExStyle.ToInt64() | Win32.WS_EX_TOOLWINDOW) & ~Win32.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, new IntPtr(newExStyle));

        bool moved = Win32.SetWindowPos(
            hwnd,
            Win32.HWND_BOTTOM,
            stageX,
            stageY,
            0,
            0,
            Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED | (showHidden ? Win32.SWP_SHOWWINDOW : 0));
        if (!moved && showHidden)
        {
            Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, origExStyle);
            return (false, "Could not show the prepared window on the background stage.", null);
        }

        var staged = new StagedWindow
        {
            Hwnd = hwnd,
            Title = title,
            ProcessName = procName,
            ProcessId = pid,
            OriginalRect = origRect,
            OriginalExStyle = origExStyle,
            StagedPosition = new Point(stageX, stageY)
        };

        _staged[hwnd] = staged;
        RecoveryStore.Save(_staged.Values);

        // Restore focus back to previous user foreground window if staging stole it
        if (currentFg != IntPtr.Zero && currentFg != hwnd &&
            Win32.GetForegroundWindow() == hwnd &&
            IsEligibleUserForeground(currentFg) && Win32.IsWindow(currentFg))
        {
            Win32.ForceRestoreForeground(currentFg);
        }

        Log($"Staged window '{title}' (0x{hwnd.ToInt64():X}) -> ({stageX}, {stageY}) [{stageArea}].");
        ActivityLog.Record("Stage", "stage_window", true, $"'{title}' -> ({stageX},{stageY}) [{stageArea}]");
        StateChanged?.Invoke();
        return (true, $"Window staged to {stageArea}.", staged);
    }

    public (bool ok, string message) RecallWindow(IntPtr hwnd, bool activate = true)
    {
        if (!_staged.TryRemove(hwnd, out var staged))
            return (false, "Window is not currently staged.");

        if (!Win32.IsWindow(hwnd))
        {
            StateChanged?.Invoke();
            return (false, "Window no longer exists.");
        }

        _recalling[hwnd] = DateTime.UtcNow;
        try
        {
            Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, staged.OriginalExStyle);

            if (Win32.IsIconic(hwnd))
                Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOP,
                staged.OriginalRect.Left,
                staged.OriginalRect.Top,
                staged.OriginalRect.Width,
                staged.OriginalRect.Height,
                Win32.SWP_FRAMECHANGED | Win32.SWP_SHOWWINDOW | (activate ? 0 : Win32.SWP_NOACTIVATE));

            if (activate)
                Win32.ForceRestoreForeground(hwnd);

            Log($"Recalled window '{staged.Title}' (0x{hwnd.ToInt64():X}) back to ({staged.OriginalRect.Left}, {staged.OriginalRect.Top}).");
            ActivityLog.Record("Stage", "recall_window", true, $"'{staged.Title}' restored to primary desktop");
            RecoveryStore.Save(_staged.Values);
            StateChanged?.Invoke();
            return (true, "Window recalled to primary desktop.");
        }
        finally
        {
            _recalling.TryRemove(hwnd, out _);
        }
    }

    public (bool ok, string message) RecallLatest()
    {
        var latest = _staged.Values.OrderByDescending(x => x.StagedAtUtc).FirstOrDefault();
        if (latest is null) return (false, "No staged windows.");
        return RecallWindow(latest.Hwnd, activate: true);
    }

    public void RecallAll()
    {
        foreach (var hwnd in _staged.Keys.ToList())
        {
            RecallWindow(hwnd, activate: false);
        }
    }

    public Bitmap? CaptureWindowBitmap(IntPtr hwnd, bool cropDwmShadow = false)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return null;
        if (!Win32.GetWindowRect(hwnd, out var rect)) return null;

        int width = Math.Clamp(rect.Width, 1, 7680);
        int height = Math.Clamp(rect.Height, 1, 4320);
        if (width <= 1 || height <= 1) return null;

        int renderWidth = width;
        int renderHeight = height;
        if (Win32.GetProcessInfo(hwnd).processName.Equals("PDS", StringComparison.OrdinalIgnoreCase) &&
            Win32.TryGetNativeWindowRect(hwnd, out var nativeRect))
        {
            // Proteus renders its entire system-DPI surface even on a monitor with a different DPI.
            renderWidth = Math.Clamp(nativeRect.Width, 1, 7680);
            renderHeight = Math.Clamp(nativeRect.Height, 1, 4320);
        }

        var bmp = new Bitmap(renderWidth, renderHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                bool ok = Win32.PrintWindow(hwnd, hdc, Win32.PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    Win32.PrintWindow(hwnd, hdc, 0);
                }
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        if (renderWidth != width || renderHeight != height)
        {
            using var nativeBitmap = bmp;
            bmp = new Bitmap(nativeBitmap, width, height);
        }

        if (cropDwmShadow &&
            Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out var dwmRect, System.Runtime.InteropServices.Marshal.SizeOf<Win32.RECT>()) == 0)
        {
            int cropX = Math.Clamp(dwmRect.Left - rect.Left, 0, width - 1);
            int cropY = Math.Clamp(dwmRect.Top - rect.Top, 0, height - 1);
            int cropW = Math.Clamp(dwmRect.Width, 1, width - cropX);
            int cropH = Math.Clamp(dwmRect.Height, 1, height - cropY);
            if (cropW < width || cropH < height)
            {
                var cropped = bmp.Clone(new Rectangle(cropX, cropY, cropW, cropH), bmp.PixelFormat);
                bmp.Dispose();
                return cropped;
            }
        }

        return bmp;
    }

    public byte[]? CaptureWindowPng(IntPtr hwnd, bool rejectBlackFrame = false)
    {
        using var bmp = CaptureWindowBitmap(hwnd);
        if (bmp is null || (rejectBlackFrame && IsBlackFrame(bmp))) return null;
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static bool IsBlackFrame(Bitmap bitmap)
    {
        for (int y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 32))
        for (int x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 32))
        {
            if ((bitmap.GetPixel(x, y).ToArgb() & 0x00ffffff) != 0) return false;
        }
        return true;
    }

    public void PruneDeadWindows()
    {
        bool changed = false;
        foreach (var hwnd in _staged.Keys.ToList())
        {
            if (!Win32.IsWindow(hwnd))
            {
                _staged.TryRemove(hwnd, out _);
                changed = true;
            }
        }
        if (changed)
        {
            RecoveryStore.Save(_staged.Values);
            StateChanged?.Invoke();
        }
    }

    private void Log(string msg) => LogEvent?.Invoke(msg);

    public void Dispose()
    {
        if (_fgHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_fgHook);
            _fgHook = IntPtr.Zero;
        }
        if (_minHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_minHook);
            _minHook = IntPtr.Zero;
        }
        RecallAll();
    }
}
