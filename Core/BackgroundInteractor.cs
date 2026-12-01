using System.Windows.Automation;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed record UiaNodeInfo(
    string RefId,
    string ControlType,
    string Name,
    string AutomationId,
    string Value,
    bool IsEnabled,
    string[] Patterns,
    int X,
    int Y,
    int Width,
    int Height);

internal sealed record BackgroundActionResult(
    bool Ok,
    string Channel,
    string Message,
    string? MatchedElement = null);

/// <summary>
/// Non-intrusive background UI interaction engine:
/// 1) Windows UI Automation (InvokePattern / ValuePattern / TogglePattern / SelectionItemPattern)
/// 2) Win32 PostMessage fallback (WM_LBUTTONDOWN/UP) for legacy Win32 controls
/// Never moves the physical mouse cursor.
/// </summary>
internal static class BackgroundInteractor
{
    public static List<UiaNodeInfo> InspectTree(IntPtr hwnd, int maxDepth = 5, int maxNodes = 120, bool includeValues = true)
    {
        var nodes = new List<UiaNodeInfo>();
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return nodes;

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return nodes;
        }

        int counter = 0;
        Walk(root, 0, maxDepth, maxNodes, ref counter, nodes, includeValues);
        return nodes;
    }

    private static void Walk(
        AutomationElement el,
        int depth,
        int maxDepth,
        int maxNodes,
        ref int counter,
        List<UiaNodeInfo> output,
        bool includeValues)
    {
        if (depth > maxDepth || output.Count >= maxNodes) return;

        try
        {
            var cur = el.Current;
            string controlType = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "Unknown";
            string name = cur.Name ?? string.Empty;
            string autoId = cur.AutomationId ?? string.Empty;

            var patterns = new List<string>();
            string value = string.Empty;

            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out _)) patterns.Add("Invoke");
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out _)) patterns.Add("Toggle");
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)) patterns.Add("Select");
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _)) patterns.Add("ExpandCollapse");
            if (el.TryGetCurrentPattern(RangeValuePattern.Pattern, out _)) patterns.Add("RangeValue");
            if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out _)) patterns.Add("Scroll");
            if (!cur.IsPassword && el.TryGetCurrentPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp)
            {
                patterns.Add("Value");
                if (includeValues)
                    try { value = vp.Current.Value ?? string.Empty; } catch { }
            }

            bool interesting = depth == 0 ||
                               patterns.Count > 0 ||
                               !string.IsNullOrWhiteSpace(name) ||
                               !string.IsNullOrWhiteSpace(autoId);

            if (interesting)
            {
                counter++;
                var rect = cur.BoundingRectangle;
                int rx = double.IsInfinity(rect.X) || double.IsNaN(rect.X) ? 0 : (int)rect.X;
                int ry = double.IsInfinity(rect.Y) || double.IsNaN(rect.Y) ? 0 : (int)rect.Y;
                int rw = double.IsInfinity(rect.Width) || double.IsNaN(rect.Width) ? 0 : (int)rect.Width;
                int rh = double.IsInfinity(rect.Height) || double.IsNaN(rect.Height) ? 0 : (int)rect.Height;

                output.Add(new UiaNodeInfo(
                    $"e{counter}",
                    controlType,
                    name,
                    autoId,
                    value,
                    cur.IsEnabled,
                    patterns.ToArray(),
                    rx, ry, rw, rh));
            }

            if (depth == maxDepth || output.Count >= maxNodes) return;

            var walker = TreeWalker.ControlViewWalker;
            var child = walker.GetFirstChild(el);
            while (child is not null && output.Count < maxNodes)
            {
                Walk(child, depth + 1, maxDepth, maxNodes, ref counter, output, includeValues);
                child = walker.GetNextSibling(child);
            }
        }
        catch
        {
            // Ignore transient UIA elements that disappeared mid-walk
        }
    }

    public static BackgroundActionResult ClickElement(
        IntPtr hwnd,
        string? nameContains = null,
        string? automationId = null,
        int? relativeX = null,
        int? relativeY = null)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return new(false, "none", "Invalid window handle.");

        // Channel 1: UI Automation semantic invocation (zero mouse hijack)
        if (!string.IsNullOrWhiteSpace(nameContains) || !string.IsNullOrWhiteSpace(automationId))
        {
            var match = FindElement(hwnd, nameContains, automationId);
            if (match is not null)
            {
                string label = $"{match.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "")}:'{match.Current.Name}'";
                try
                {
                    if (match.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                    {
                        inv.Invoke();
                        return new(true, "uia-invoke", "Invoked element silently via UIA InvokePattern.", label);
                    }
                    if (match.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                    {
                        tog.Toggle();
                        return new(true, "uia-toggle", "Toggled element silently via UIA TogglePattern.", label);
                    }
                    if (match.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                    {
                        sel.Select();
                        return new(true, "uia-select", "Selected element silently via UIA SelectionItemPattern.", label);
                    }
                }
                catch (Exception ex)
                {
                    // Fallback: when a window is staged off-screen, WinForms/Win32 UIA InvokePattern
                    // can throw InvalidOperationException due to IsOffscreen=true.
                    // Dispatching directly to the control's NativeWindowHandle bypasses that cleanly!
                    int childHandleInt = 0;
                    try { childHandleInt = match.Current.NativeWindowHandle; } catch { }
                    if (childHandleInt != 0)
                    {
                        var childHwnd = new IntPtr(childHandleInt);
                        string ct = match.Current.ControlType?.ProgrammaticName ?? string.Empty;
                        if (ct.EndsWith("Button", StringComparison.OrdinalIgnoreCase))
                        {
                            Win32.PostMessage(childHwnd, Win32.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                            return new(true, "win32-bm-click", "UIA offscreen fallback: clicked button silently via BM_CLICK.", label);
                        }
                        Win32.PostMessage(childHwnd, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), Win32.MakeLParam(4, 4));
                        Thread.Sleep(20);
                        Win32.PostMessage(childHwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, Win32.MakeLParam(4, 4));
                        return new(true, "win32-child-postmessage", "UIA offscreen fallback: clicked child HWND silently via PostMessage.", label);
                    }

                    return new(false, "uia-error", $"UIA pattern execution failed: {ex.Message}", label);
                }
            }
        }

        // Channel 2: Win32 PostMessage click fallback
        if (relativeX.HasValue && relativeY.HasValue)
        {
            IntPtr lParam = Win32.MakeLParam(relativeX.Value, relativeY.Value);
            Win32.PostMessage(hwnd, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
            Thread.Sleep(25);
            Win32.PostMessage(hwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
            return new(true, "win32-postmessage", $"Dispatched background click at ({relativeX.Value}, {relativeY.Value}).");
        }

        return new(false, "none", "No matching UIA element found and no fallback coordinates provided.");
    }

    public static BackgroundActionResult SetText(
        IntPtr hwnd,
        string text,
        string? nameContains = null,
        string? automationId = null)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return new(false, "none", "Invalid window handle.");

        var match = FindElement(hwnd, nameContains, automationId, requireValuePattern: true);
        if (match is null)
            return new(false, "uia", "No matching editable UIA element (ValuePattern) found.");

        string label = $"{match.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "")}:'{match.Current.Name}'";
        try
        {
            if (match.TryGetCurrentPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp)
            {
                if (vp.Current.IsReadOnly)
                    return new(false, "uia-value", "Target element is read-only.", label);

                vp.SetValue(text);
                return new(true, "uia-value", "Set text silently via UIA ValuePattern (clipboard untouched).", label);
            }
            return new(false, "uia-value", "Element does not support ValuePattern.", label);
        }
        catch (Exception ex)
        {
            return new(false, "uia-error", $"SetValue failed: {ex.Message}", label);
        }
    }

    private static AutomationElement? FindElement(
        IntPtr hwnd,
        string? nameContains,
        string? automationId,
        bool requireValuePattern = false,
        int maxDepth = 24)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); }
        catch { return null; }

        var queue = new Queue<(AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));
        const int maxNodes = 4096;
        int visited = 0;

        // Mini-program buttons live below nested Chromium document containers.
        // Bound the total traversal as well as depth so a missing selector is cheap.
        while (queue.Count > 0 && visited++ < maxNodes)
        {
            var (curEl, depth) = queue.Dequeue();
            try
            {
                var cur = curEl.Current;
                bool idMatch = !string.IsNullOrWhiteSpace(automationId) &&
                               string.Equals(cur.AutomationId, automationId, StringComparison.OrdinalIgnoreCase);
                bool nameMatch = !string.IsNullOrWhiteSpace(nameContains) &&
                                 (cur.Name?.Contains(nameContains, StringComparison.OrdinalIgnoreCase) ?? false);
                bool wildcardEditable = requireValuePattern &&
                                        string.IsNullOrWhiteSpace(automationId) &&
                                        string.IsNullOrWhiteSpace(nameContains) &&
                                        curEl.TryGetCurrentPattern(ValuePattern.Pattern, out _);

                if (idMatch || nameMatch || wildcardEditable)
                {
                    if (!requireValuePattern || curEl.TryGetCurrentPattern(ValuePattern.Pattern, out _))
                        return curEl;
                }

                if (depth < maxDepth)
                {
                    var walker = TreeWalker.ControlViewWalker;
                    var child = walker.GetFirstChild(curEl);
                    while (child is not null && visited + queue.Count < maxNodes)
                    {
                        queue.Enqueue((child, depth + 1));
                        child = walker.GetNextSibling(child);
                    }
                }
            }
            catch
            {
                // skip stale element
            }
        }
        return null;
    }
}
