using System.Collections.Concurrent;
using System.Windows.Automation;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed record ComputerUseRequest(
    IntPtr Hwnd,
    string Action,
    int? X = null,
    int? Y = null,
    int? EndX = null,
    int? EndY = null,
    int? Steps = null,
    int? DurationMs = null,
    string? Button = "left",
    string? Text = null,
    string[]? Keys = null,
    int? ScrollX = null,
    int? ScrollY = null);

internal sealed record ComputerUseResult(
    bool Ok,
    string Action,
    string Channel,
    string Message,
    string? MatchedElement = null,
    bool NeedsHumanTakeover = false);

/// <summary>
/// Translates standard Computer Use actions (OpenAI / Claude / DeepSeek vision coordinate actions)
/// into zero-hijack background Windows operations:
/// 1) Screen coordinate -> UIA AutomationElement.FromPoint -> semantic Invoke/Toggle/Select/ValuePattern
/// 2) Deepest child HWND -> Win32 BM_CLICK / WM_LBUTTONDOWN / WM_CHAR / WM_KEYDOWN / WM_MOUSEWHEEL
/// Never moves the physical mouse cursor or steals active foreground focus.
/// </summary>
internal sealed class ComputerUseExecutor
{
    private readonly ConcurrentDictionary<IntPtr, (int relX, int relY, IntPtr childHwnd)> _lastTarget = new();

    public ComputerUseResult Execute(ComputerUseRequest req)
    {
        if (req.Hwnd == IntPtr.Zero || !Win32.IsWindow(req.Hwnd))
            return new(false, req.Action, "none", "Invalid or closed window handle.");

        if (!Win32.GetWindowRect(req.Hwnd, out var winRect))
            return new(false, req.Action, "none", "Failed to read window bounds.");

        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        return action switch
        {
            "click" => HandleClick(req, winRect, doubleClick: false),
            "double_click" => HandleClick(req, winRect, doubleClick: true),
            "drag" => HandleDrag(req, winRect),
            "move" => HandleMove(req, winRect),
            "type" => HandleType(req, winRect),
            "keypress" => HandleKeyPress(req, winRect),
            "hold_key" => HandleHoldKey(req, winRect),
            "scroll" => HandleScroll(req, winRect),
            "wait" => HandleWait(req.DurationMs ?? 500),
            _ => new(false, action, "none", $"Unsupported computer_use action: {req.Action}")
        };
    }

    private ComputerUseResult HandleMove(ComputerUseRequest req, Win32.RECT winRect)
    {
        int rx = req.X ?? 0;
        int ry = req.Y ?? 0;
        var (childHwnd, clientPt) = Win32.ResolveDeepestChildAtScreenPoint(req.Hwnd, winRect.Left + rx, winRect.Top + ry);
        _lastTarget[req.Hwnd] = (rx, ry, childHwnd);
        if (Win32.GetProcessInfo(req.Hwnd).processName.Equals("PDS", StringComparison.OrdinalIgnoreCase))
        {
            clientPt = Win32.ToNativeWindowPoint(childHwnd, clientPt);
            bool posted = Win32.PostMessage(childHwnd, Win32.WM_MOUSEMOVE, IntPtr.Zero,
                Win32.MakeLParam(clientPt.X, clientPt.Y));
            return new(posted, "move", "proteus-wm-mousemove", posted
                ? $"Posted Proteus pointer motion at ({rx},{ry}) without moving the physical cursor."
                : "Proteus rejected the background pointer motion.");
        }
        return new(true, "move", "virtual-pointer", $"Virtual pointer positioned at ({rx}, {ry}) without moving physical mouse.");
    }

    private ComputerUseResult HandleClick(ComputerUseRequest req, Win32.RECT winRect, bool doubleClick)
    {
        if (!req.X.HasValue || !req.Y.HasValue)
            return new(false, req.Action, "none", "Missing x/y coordinates for click.");

        int rx = req.X.Value;
        int ry = req.Y.Value;
        int screenX = winRect.Left + rx;
        int screenY = winRect.Top + ry;
        bool isRight = string.Equals(req.Button, "right", StringComparison.OrdinalIgnoreCase);

        var (childHwnd, clientPt) = Win32.ResolveDeepestChildAtScreenPoint(req.Hwnd, screenX, screenY);
        _lastTarget[req.Hwnd] = (rx, ry, childHwnd);

        // Channel 1: Try UIA FromPoint semantic click for standard left single-click (strictly verified against target PID)
        string? matchedLabel = null;
        _ = Win32.GetWindowThreadProcessId(req.Hwnd, out uint targetPid);
        if (!isRight && !doubleClick)
        {
            try
            {
                var el = AutomationElement.FromPoint(new System.Windows.Point(screenX, screenY));
                if (el is not null && el.Current.ProcessId == (int)targetPid)
                {
                    var cur = el.Current;
                    string ct = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "Control";
                    matchedLabel = $"{ct}:'{cur.Name}'";

                    if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                    {
                        try
                        {
                            inv.Invoke();
                            return new(true, "click", "uia-frompoint-invoke", $"Clicked ({rx},{ry}) silently via UIA InvokePattern.", matchedLabel);
                        }
                        catch
                        {
                            // Offscreen WinForms button rejects InvokePattern -> fall through to BM_CLICK
                            int nativeH = 0;
                            try { nativeH = cur.NativeWindowHandle; } catch { }
                            IntPtr btnHwnd = nativeH != 0 ? new IntPtr(nativeH) : childHwnd;
                            if (ct.Equals("Button", StringComparison.OrdinalIgnoreCase))
                            {
                                bool posted = Win32.PostMessage(btnHwnd, Win32.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                                return new(posted, "click", "win32-bm-click", posted ? $"Clicked ({rx},{ry}) silently via offscreen BM_CLICK." : $"PostMessage(BM_CLICK) rejected by OS (check UIPI/elevation) for HWND 0x{btnHwnd.ToInt64():X}.", matchedLabel);
                            }
                        }
                    }

                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                    {
                        try
                        {
                            tog.Toggle();
                            return new(true, "click", "uia-frompoint-toggle", $"Toggled ({rx},{ry}) silently via UIA TogglePattern.", matchedLabel);
                        }
                        catch { /* fall through */ }
                    }

                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                    {
                        try
                        {
                            sel.Select();
                            return new(true, "click", "uia-frompoint-select", $"Selected ({rx},{ry}) silently via UIA SelectionItemPattern.", matchedLabel);
                        }
                        catch { /* fall through */ }
                    }
                }
            }
            catch
            {
                // FromPoint may fail on custom/offscreen windows; fall through to PostMessage
            }
        }

        // Channel 2: Deepest child HWND background PostMessage click (zero physical mouse hijack)
        if (Win32.GetProcessInfo(req.Hwnd).processName.Equals("PDS", StringComparison.OrdinalIgnoreCase))
            clientPt = Win32.ToNativeWindowPoint(childHwnd, clientPt);
        IntPtr lParam = Win32.MakeLParam(clientPt.X, clientPt.Y);
        if (isRight)
        {
            bool okDown = Win32.PostMessage(childHwnd, Win32.WM_RBUTTONDOWN, new IntPtr(Win32.MK_RBUTTON), lParam);
            Thread.Sleep(20);
            bool okUp = Win32.PostMessage(childHwnd, Win32.WM_RBUTTONUP, IntPtr.Zero, lParam);
            bool ok = okDown && okUp;
            return new(ok, "click", "win32-postmessage-right", ok ? $"Right-clicked ({rx},{ry}) silently on child HWND 0x{childHwnd.ToInt64():X}." : $"PostMessage(WM_RBUTTON*) rejected by OS (UIPI/invalid handle) on HWND 0x{childHwnd.ToInt64():X}.", matchedLabel);
        }

        if (doubleClick)
        {
            bool ok1 = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
            bool ok2 = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
            Thread.Sleep(25);
            bool ok3 = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONDBLCLK, new IntPtr(Win32.MK_LBUTTON), lParam);
            bool ok4 = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
            bool ok = ok1 && ok2 && ok3 && ok4;
            return new(ok, "double_click", "win32-postmessage-dblclick", ok ? $"Double-clicked ({rx},{ry}) silently on child HWND 0x{childHwnd.ToInt64():X}." : $"PostMessage(WM_LBUTTONDBLCLK) rejected by OS on HWND 0x{childHwnd.ToInt64():X}.", matchedLabel);
        }

        // If target child is a standard Win32 Button class, BM_CLICK is more reliable off-screen
        var cls = Win32.GetWindowClassName(childHwnd);
        if (cls.Contains("BUTTON", StringComparison.OrdinalIgnoreCase))
        {
            bool ok = Win32.PostMessage(childHwnd, Win32.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            return new(ok, "click", "win32-bm-click", ok ? $"Clicked ({rx},{ry}) silently via child BUTTON BM_CLICK." : $"PostMessage(BM_CLICK) rejected by OS on HWND 0x{childHwnd.ToInt64():X}.", matchedLabel);
        }

        bool dOk = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
        Thread.Sleep(20);
        bool uOk = Win32.PostMessage(childHwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
        bool postedClick = dOk && uOk;
        return new(postedClick, "click", "win32-postmessage", postedClick ? $"Clicked ({rx},{ry}) silently on child HWND 0x{childHwnd.ToInt64():X}." : $"PostMessage(WM_LBUTTON*) rejected by OS (UIPI/invalid handle) on HWND 0x{childHwnd.ToInt64():X}.", matchedLabel);
    }

    private ComputerUseResult HandleType(ComputerUseRequest req, Win32.RECT winRect)
    {
        string text = req.Text ?? string.Empty;
        if (string.IsNullOrEmpty(text))
            return new(true, "type", "noop", "Empty text ignored.");

        // Resolve target point: explicit x/y -> last clicked point -> first editable UIA control
        int? rx = req.X;
        int? ry = req.Y;
        IntPtr childHwnd = req.Hwnd;

        if (rx.HasValue && ry.HasValue)
        {
            (childHwnd, _) = Win32.ResolveDeepestChildAtScreenPoint(req.Hwnd, winRect.Left + rx.Value, winRect.Top + ry.Value);
            _lastTarget[req.Hwnd] = (rx.Value, ry.Value, childHwnd);
        }
        else if (_lastTarget.TryGetValue(req.Hwnd, out var last))
        {
            rx = last.relX;
            ry = last.relY;
            childHwnd = Win32.IsWindow(last.childHwnd) ? last.childHwnd : req.Hwnd;
        }

        // Channel 1: Try UIA ValuePattern at target point (cleanest, zero clipboard, zero focus; strictly verified against target PID)
        if (rx.HasValue && ry.HasValue)
        {
            try
            {
                _ = Win32.GetWindowThreadProcessId(req.Hwnd, out uint targetPid);
                var el = AutomationElement.FromPoint(new System.Windows.Point(winRect.Left + rx.Value, winRect.Top + ry.Value));
                if (el is not null && el.Current.ProcessId == (int)targetPid && el.TryGetCurrentPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
                {
                    string existing = string.Empty;
                    try { existing = vp.Current.Value ?? string.Empty; } catch { }
                    vp.SetValue(existing + text);
                    return new(true, "type", "uia-value-append", $"Typed {text.Length} chars silently via UIA ValuePattern (clipboard untouched).", el.Current.Name);
                }
            }
            catch { /* fall through */ }
        }

        // Channel 2: PostMessage WM_CHAR directly to child HWND (supports Unicode/Chinese, zero focus steal)
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                Win32.PostMessage(childHwnd, Win32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero);
                Win32.PostMessage(childHwnd, Win32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero);
            }
            else if (ch != '\r')
            {
                Win32.PostMessage(childHwnd, Win32.WM_CHAR, new IntPtr(ch), IntPtr.Zero);
            }
            Thread.Sleep(5);
        }

        return new(true, "type", "win32-wm-char", $"Typed {text.Length} chars silently via WM_CHAR to HWND 0x{childHwnd.ToInt64():X}.");
    }

    private ComputerUseResult HandleKeyPress(ComputerUseRequest req, Win32.RECT winRect)
    {
        var keys = req.Keys ?? [];
        if (keys.Length == 0)
            return new(false, "keypress", "none", "No keys provided.");

        IntPtr targetHwnd = req.Hwnd;
        if (_lastTarget.TryGetValue(req.Hwnd, out var last) && Win32.IsWindow(last.childHwnd))
            targetHwnd = last.childHwnd;

        foreach (var k in keys)
        {
            int vk = MapVirtualKey(k);
            if (vk == 0) continue;
            Win32.PostMessage(targetHwnd, Win32.WM_KEYDOWN, new IntPtr(vk), IntPtr.Zero);
            Thread.Sleep(15);
            Win32.PostMessage(targetHwnd, Win32.WM_KEYUP, new IntPtr(vk), IntPtr.Zero);
        }

        return new(true, "keypress", "win32-wm-key", $"Sent keys [{string.Join("+", keys)}] silently to HWND 0x{targetHwnd.ToInt64():X}.");
    }

    private ComputerUseResult HandleScroll(ComputerUseRequest req, Win32.RECT winRect)
    {
        int rx = req.X ?? (winRect.Width / 2);
        int ry = req.Y ?? (winRect.Height / 2);
        int screenX = winRect.Left + rx;
        int screenY = winRect.Top + ry;
        int delta = -(req.ScrollY ?? 3) * 120; // OpenAI positive scroll_y = scroll down -> negative WM_MOUSEWHEEL delta

        var (childHwnd, _) = Win32.ResolveDeepestChildAtScreenPoint(req.Hwnd, screenX, screenY);
        IntPtr wParam = Win32.MakeWParam(0, delta);
        IntPtr lParam = Win32.MakeLParam(screenX, screenY);
        Win32.PostMessage(childHwnd, Win32.WM_MOUSEWHEEL, wParam, lParam);

        return new(true, "scroll", "win32-wm-mousewheel", $"Scrolled delta={delta} silently at ({rx},{ry}).");
    }

    private ComputerUseResult HandleDrag(ComputerUseRequest req, Win32.RECT winRect)
    {
        if (!req.X.HasValue || !req.Y.HasValue || !req.EndX.HasValue || !req.EndY.HasValue)
            return new(false, "drag", "none", "Missing x, y, endX, or endY for background drag.");

        int startScreenX = winRect.Left + req.X.Value;
        int startScreenY = winRect.Top + req.Y.Value;
        int endScreenX = winRect.Left + req.EndX.Value;
        int endScreenY = winRect.Top + req.EndY.Value;

        var (childHwnd, startPt) = Win32.ResolveDeepestChildAtScreenPoint(req.Hwnd, startScreenX, startScreenY);
        var endPt = new Win32.POINT { X = endScreenX, Y = endScreenY };
        Win32.ScreenToClient(childHwnd, ref endPt);
        if (Win32.GetProcessInfo(req.Hwnd).processName.Equals("PDS", StringComparison.OrdinalIgnoreCase))
        {
            startPt = Win32.ToNativeWindowPoint(childHwnd, startPt);
            endPt = Win32.ToNativeWindowPoint(childHwnd, endPt);
        }

        int steps = Math.Clamp(req.Steps ?? 12, 2, 60);
        int durationMs = Math.Clamp(req.DurationMs ?? 180, 20, 3000);
        int stepDelay = Math.Max(5, durationMs / steps);

        IntPtr startLParam = Win32.MakeLParam(startPt.X, startPt.Y);
        Win32.PostMessage(childHwnd, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), startLParam);

        for (int i = 1; i <= steps; i++)
        {
            int curX = startPt.X + ((endPt.X - startPt.X) * i / steps);
            int curY = startPt.Y + ((endPt.Y - startPt.Y) * i / steps);
            Win32.PostMessage(childHwnd, Win32.WM_MOUSEMOVE, new IntPtr(Win32.MK_LBUTTON), Win32.MakeLParam(curX, curY));
            Thread.Sleep(stepDelay);
        }

        IntPtr endLParam = Win32.MakeLParam(endPt.X, endPt.Y);
        Win32.PostMessage(childHwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, endLParam);
        _lastTarget[req.Hwnd] = (req.EndX.Value, req.EndY.Value, childHwnd);

        return new(true, "drag", "win32-interpolated-drag",
            $"Dragged silently from ({req.X},{req.Y}) to ({req.EndX},{req.EndY}) in {steps} steps on HWND 0x{childHwnd.ToInt64():X} without moving physical mouse.");
    }

    private ComputerUseResult HandleHoldKey(ComputerUseRequest req, Win32.RECT winRect)
    {
        var keys = req.Keys ?? [];
        if (keys.Length == 0)
            return new(false, "hold_key", "none", "No keys provided for hold_key.");

        IntPtr targetHwnd = req.Hwnd;
        if (_lastTarget.TryGetValue(req.Hwnd, out var last) && Win32.IsWindow(last.childHwnd))
            targetHwnd = last.childHwnd;

        int durationMs = Math.Clamp(req.DurationMs ?? 300, 30, 5000);
        var vks = keys.Select(MapVirtualKey).Where(v => v != 0).ToArray();
        if (vks.Length == 0)
            return new(false, "hold_key", "none", "No recognized keys.");

        foreach (int vk in vks)
            Win32.PostMessage(targetHwnd, Win32.WM_KEYDOWN, new IntPtr(vk), IntPtr.Zero);

        // Repeat WM_KEYDOWN gently during hold for games/canvas apps that poll repeat messages
        int elapsed = 0;
        while (elapsed < durationMs)
        {
            int slice = Math.Min(40, durationMs - elapsed);
            Thread.Sleep(slice);
            elapsed += slice;
            if (elapsed < durationMs)
            {
                foreach (int vk in vks)
                    Win32.PostMessage(targetHwnd, Win32.WM_KEYDOWN, new IntPtr(vk), new IntPtr(0x40000001));
            }
        }

        for (int i = vks.Length - 1; i >= 0; i--)
            Win32.PostMessage(targetHwnd, Win32.WM_KEYUP, new IntPtr(vks[i]), IntPtr.Zero);

        return new(true, "hold_key", "win32-wm-hold-key",
            $"Held keys [{string.Join("+", keys)}] for {durationMs}ms silently on HWND 0x{targetHwnd.ToInt64():X}.");
    }

    private static ComputerUseResult HandleWait(int ms)
    {
        Thread.Sleep(Math.Clamp(ms, 50, 10000));
        return new(true, "wait", "timer", $"Waited {ms}ms.");
    }

    private static int MapVirtualKey(string keyName)
    {
        string k = keyName.Trim().ToUpperInvariant();
        return k switch
        {
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "SPACE" => 0x20,
            "UP" or "ARROWUP" => 0x26,
            "DOWN" or "ARROWDOWN" => 0x28,
            "LEFT" or "ARROWLEFT" => 0x25,
            "RIGHT" or "ARROWRIGHT" => 0x27,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            _ when k.Length == 1 && char.IsLetterOrDigit(k[0]) => k[0],
            _ => 0
        };
    }
}
