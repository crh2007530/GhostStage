using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Windows.Automation;
using GhostStage.Native;

namespace GhostStage.Core;

internal static class WindowControlScan
{
    private static readonly SemaphoreSlim ScanSlot = new(1);
    private static readonly (string Name, AutomationProperty Property)[] PatternProperties = typeof(AutomationElement)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(field => field.Name.StartsWith("Is", StringComparison.Ordinal) && field.Name.EndsWith("PatternAvailableProperty", StringComparison.Ordinal))
        .Select(field => (field.Name[2..^"PatternAvailableProperty".Length], (AutomationProperty)field.GetValue(null)!))
        .ToArray();

    internal sealed record Control(int Id, int? ParentId, string Name, string AutomationId,
        string ControlType, string ClassName, string Framework, bool Enabled, bool Offscreen,
        long NativeHwnd, string[] Patterns, bool IsControlElement, WindowBounds? Bounds,
        bool? ValueReadOnly = null, bool? RangeReadOnly = null);

    internal sealed record WindowBounds(double X, double Y, double Width, double Height);

    internal sealed record MenuItem(int Id, int? ParentId, string Label, uint? CommandId,
        bool Enabled, bool HasSubmenu, bool OwnerDrawn);

    public static async Task<(bool Ok, object Result)> ScanAsync(IntPtr hwnd, int maxDepth, int maxNodes, CancellationToken token,
        string? saveProfile = null)
    {
        uint thread = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (thread == 0) return (false, new { ok = false, reason = "invalid_hwnd" });
        if (!ScanSlot.Wait(0)) return (false, new { ok = false, reason = "control_scan_busy" });

        var work = Task.Run(() =>
        {
            try { return Scan(hwnd, pid, Math.Clamp(maxDepth, 1, 40), Math.Clamp(maxNodes, 1, 1200), saveProfile, token); }
            finally { ScanSlot.Release(); }
        });
        try { return await work.WaitAsync(TimeSpan.FromSeconds(15), token); }
        catch (TimeoutException) { return (false, new { ok = false, reason = "control_provider_timeout" }); }
    }

    private static (bool Ok, object Result) Scan(IntPtr hwnd, uint pid, int maxDepth, int maxNodes, string? profile, CancellationToken token)
    {
        var time = Stopwatch.StartNew();
        var controls = new List<Control>();
        var menus = new List<MenuItem>();
        var limits = new HashSet<string>();
        int providerErrors = 0;
        int foreignSubtrees = 0;
        var cache = new CacheRequest { TreeScope = TreeScope.Element, TreeFilter = Automation.RawViewCondition };
        foreach (var property in new[] { AutomationElement.ProcessIdProperty, AutomationElement.IsPasswordProperty,
            AutomationElement.NameProperty, AutomationElement.AutomationIdProperty, AutomationElement.ControlTypeProperty,
            AutomationElement.ClassNameProperty, AutomationElement.FrameworkIdProperty, AutomationElement.IsEnabledProperty,
            AutomationElement.IsOffscreenProperty, AutomationElement.NativeWindowHandleProperty,
            AutomationElement.IsControlElementProperty, AutomationElement.BoundingRectangleProperty,
            ValuePattern.IsReadOnlyProperty, RangeValuePattern.IsReadOnlyProperty }) cache.Add(property);
        foreach (var pattern in PatternProperties) cache.Add(pattern.Property);
        bool havePosition = Win32.TryGetNativeWindowRect(hwnd, out var windowRect);
        try
        {
            using var active = cache.Activate();
            Visit(AutomationElement.FromHandle(hwnd).GetUpdatedCache(cache), null, 0);
        }
        catch (Exception ex) when (IsProviderFailure(ex)) { providerErrors++; }
        IntPtr nativeMenu = GetMenu(hwnd);
        if (nativeMenu != IntPtr.Zero) VisitMenu(nativeMenu, null, 0);
        Win32.GetWindowThreadProcessId(hwnd, out uint finalPid);
        if (finalPid != pid) return (false, new { ok = false, reason = "window_changed_during_scan" });

        var duplicateIds = controls.Where(c => c.AutomationId.Length > 0)
            .GroupBy(c => c.AutomationId).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        var duplicateNameSelectors = controls.Where(c => c.Name.Length > 0)
            .GroupBy(c => (c.ControlType, c.Name)).Where(g => g.Count() > 1)
            .Select(g => new { g.Key.ControlType, g.Key.Name }).ToArray();
        if (profile is not null)
        {
            if (controls.Count == 0) return (false, new { ok = false, reason = "no_controls_to_index" });
            try
            {
                token.ThrowIfCancellationRequested();
                if (time.Elapsed >= TimeSpan.FromSeconds(15)) return (false, new { ok = false, reason = "control_provider_timeout" });
                ControlProfile.Write(profile, hwnd, pid, controls, menus, limits.Count > 0 || providerErrors > 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return (false, new { ok = false, reason = "control_profile_not_saved", message = ex.Message });
            }
        }
        return (true, new { ok = true, hwnd = hwnd.ToInt64(), pid, controls, nativeMenuItems = menus,
            duplicateIds, duplicateNameSelectors, providerErrors, foreignSubtrees,
            truncated = limits.Count > 0, reachedLimits = limits, maxDepth, maxNodes,
            savedProfile = profile, elapsedMs = time.ElapsedMilliseconds, boundsSpace = "window-relative physical pixels, observational only",
            scope = "Current window UIA RawView and native menu. Lazy, private, and owner-drawn controls may expose only a container or no metadata." });

        void Visit(AutomationElement element, int? parent, int depth)
        {
            try
            {
                var cur = element.Cached;
                if (cur.ProcessId != pid) { foreignSubtrees++; return; }
                int id = controls.Count + 1;
                var patterns = cur.IsPassword ? [] : PatternProperties
                    .Where(p => element.GetCachedPropertyValue(p.Property, true) is true).Select(p => p.Name).ToArray();
                var rectangle = cur.BoundingRectangle;
                WindowBounds? bounds = havePosition && !cur.IsPassword && !rectangle.IsEmpty &&
                    double.IsFinite(rectangle.X) && double.IsFinite(rectangle.Y) &&
                    double.IsFinite(rectangle.Width) && double.IsFinite(rectangle.Height) && rectangle.Width > 0 && rectangle.Height > 0
                    ? new(rectangle.X - windowRect.Left, rectangle.Y - windowRect.Top, rectangle.Width, rectangle.Height) : null;
                controls.Add(new(id, parent, cur.IsPassword ? "" : cur.Name ?? "", cur.IsPassword ? "" : cur.AutomationId ?? "",
                    cur.ControlType?.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal) ?? "Unknown",
                    cur.ClassName ?? "", cur.FrameworkId ?? "", cur.IsEnabled, cur.IsOffscreen,
                    unchecked((uint)cur.NativeWindowHandle), patterns, cur.IsControlElement && !cur.IsPassword, bounds,
                    cur.IsPassword ? null : element.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) as bool?,
                    cur.IsPassword ? null : element.GetCachedPropertyValue(RangeValuePattern.IsReadOnlyProperty, true) as bool?));
                var children = element.FindAll(TreeScope.Children, Automation.RawViewCondition);
                foreach (AutomationElement child in children)
                {
                    if (depth >= maxDepth) { limits.Add("uia_depth"); break; }
                    if (controls.Count >= maxNodes) { limits.Add("uia_nodes"); break; }
                    Visit(child, id, depth + 1);
                }
            }
            catch (Exception ex) when (IsProviderFailure(ex)) { providerErrors++; }
        }

        void VisitMenu(IntPtr menu, int? parent, int depth)
        {
            int count = GetMenuItemCount(menu);
            for (int position = 0; position < count; position++)
            {
                if (depth >= maxDepth) { limits.Add("menu_depth"); return; }
                if (menus.Count >= maxNodes) { limits.Add("menu_items"); return; }
                uint state = GetMenuState(menu, (uint)position, 0x400);
                if (state == uint.MaxValue) { providerErrors++; continue; }
                if ((state & 0x800) != 0) continue;
                var label = new StringBuilder(512);
                GetMenuString(menu, (uint)position, label, label.Capacity, 0x400);
                IntPtr submenu = GetSubMenu(menu, position);
                uint command = GetMenuItemID(menu, position);
                int id = menus.Count + 1;
                menus.Add(new(id, parent, label.ToString(), command == uint.MaxValue ? null : command,
                    (state & 3) == 0, submenu != IntPtr.Zero, (state & 0x100) != 0));
                if (submenu != IntPtr.Zero) VisitMenu(submenu, id, depth + 1);
            }
        }
    }

    private static bool IsProviderFailure(Exception ex) => ex is COMException or
        InvalidOperationException or ArgumentException or UnauthorizedAccessException or TimeoutException;

    [DllImport("user32.dll")] private static extern IntPtr GetMenu(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] private static extern IntPtr GetSubMenu(IntPtr menu, int position);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(IntPtr menu, int position);
    [DllImport("user32.dll")] private static extern uint GetMenuState(IntPtr menu, uint position, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMenuStringW", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(IntPtr menu, uint position, StringBuilder label, int size, uint flags);
}
