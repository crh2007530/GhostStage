using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GhostStage.Native;

namespace GhostStage.Core;

internal static class WindowCompatibility
{
    private static readonly (string Pattern, string Action)[] Operations =
    [
        ("Invoke", "invoke"), ("Value", "set_value"), ("Toggle", "toggle"), ("SelectionItem", "select"),
        ("ExpandCollapse", "expand"), ("ExpandCollapse", "collapse"),
        ("RangeValue", "set_range"), ("Scroll", "scroll")
    ];

    public static async Task<(bool Ok, object Result)> PrepareAsync(IntPtr hwnd, bool refresh, bool? staged, CancellationToken token)
    {
        try
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return Fail("invalid_window");
            var app = ControlProfile.Identity(hwnd, pid);
            string process = Path.GetFileNameWithoutExtension(app.Executable);
            string route = ApplicationInventory.Tool(process);
            string keyInput = app.Executable.ToUpperInvariant() + "\0" + app.WindowClass + "\0" + app.WindowTitle;
            string key = "auto-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput)))[..24].ToLowerInvariant();
            ControlProfile.Snapshot? index = null;
            if (!refresh)
            {
                try { index = ControlProfile.Load(key, hwnd, pid); }
                catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { }
            }
            bool cached = index is not null;
            if (index is null)
            {
                var scan = await WindowControlScan.ScanAsync(hwnd, 16, 500, token, key);
                if (!scan.Ok)
                    return (false, new { ok = false, status = "scan_incomplete", hwnd = hwnd.ToInt64(),
                        nativeRouteHint = route, scan = scan.Result, verified = false });
                index = ControlProfile.Load(key, hwnd, pid);
            }

            bool winForms = app.WindowClass.StartsWith("WindowsForms10.", StringComparison.OrdinalIgnoreCase);
            var actionable = index.Controls
                .Where(row => row.Control.ParentId.HasValue && row.Control.Enabled && row.Selector is not null)
                .Select(row => new
                {
                    controlId = row.Control.Id,
                    row.Control.Name,
                    row.Control.ControlType,
                    row.Selector,
                    row.Control.Bounds,
                    actions = Operations.Where(operation => row.Control.Patterns.Contains(operation.Pattern, StringComparer.Ordinal) &&
                        (!winForms || operation.Action != "toggle") &&
                        (operation.Action != "set_value" || row.Control.ValueReadOnly == false) &&
                        (operation.Action != "set_range" || row.Control.RangeReadOnly == false)).Select(operation => operation.Action).ToArray()
                })
                .Where(row => row.actions.Length != 0).ToArray();
            string state = actionable.Length > 0 ? "controls_available" :
                index.NativeMenuItems.Count(menu => menu.CommandId.HasValue) > 0 ? "native_menu_inventory_only" : "no_semantic_controls_observed";
            return (true, new { ok = true, status = state, hwnd = hwnd.ToInt64(), profile = key,
                source = cached ? "saved_profile" : "live_scan", staged, verified = false, app,
                nativeRouteHint = route == "scan_window_controls" ? null : route,
                counts = new { exposedControls = index.Controls.Length, actionableCandidates = actionable.Length,
                    nativeMenuCommands = index.NativeMenuItems.Count(menu => menu.CommandId.HasValue) },
                coveragePartial = index.Partial, actionableControls = actionable.Take(40).ToArray(),
                nextTool = actionable.Length > 0 ? "ui_workflow" : "discover_apps",
                note = "Candidate operations depend on the live control. Stage the intended window and verify the result after each state change. Use refresh after navigating or changing the layout." });
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return (false, new { ok = false, status = "prepare_failed", message = error.Message, verified = false });
        }
    }

    private static (bool Ok, object Result) Fail(string state) => (false, new { ok = false, status = state, verified = false });
}
