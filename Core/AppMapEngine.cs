using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed record CachedControl(
    string Key,
    string ControlType,
    string Name,
    string AutomationId,
    string[] Patterns,
    int RelX,
    int RelY,
    int Width,
    int Height,
    string BestChannel,
    int HitCount);

internal sealed class AppSemanticMap
{
    public string ProcessName { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<CachedControl> Controls { get; set; } = [];
}

/// <summary>
/// Universal self-learning semantic UI map for ANY Windows application.
/// Scans interactive controls once (zero screenshots), compresses & persists them per app,
/// then resolves natural-language intents in milliseconds without ever taking a screenshot.
/// </summary>
internal sealed class AppMapEngine
{
    private static readonly string MapDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "AppMaps");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly ConcurrentDictionary<string, AppSemanticMap> _cache = new(StringComparer.OrdinalIgnoreCase);

    public (AppSemanticMap map, long elapsedMs, bool fromCache) LearnOrLoad(IntPtr hwnd, bool forceRefresh = false, StageManager? stage = null, bool includeOcr = false)
    {
        var sw = Stopwatch.StartNew();
        var (_, procName) = Win32.GetProcessInfo(hwnd);
        if (string.IsNullOrWhiteSpace(procName)) procName = $"hwnd_{hwnd.ToInt64()}";

        if (!forceRefresh)
        {
            if (_cache.TryGetValue(procName, out var memMap) && memMap.Controls.Count > 0)
            {
                sw.Stop();
                return (memMap, sw.ElapsedMilliseconds, true);
            }

            var diskMap = TryLoadFromDisk(procName);
            if (diskMap is not null && diskMap.Controls.Count > 0)
            {
                _cache[procName] = diskMap;
                sw.Stop();
                return (diskMap, sw.ElapsedMilliseconds, true);
            }
        }

        // Scan live UIA tree once (zero screenshot!) and compress to interactive elements only
        Win32.GetWindowRect(hwnd, out var winRect);
        var rawNodes = BackgroundInteractor.InspectTree(hwnd, maxDepth: 6, maxNodes: 260);
        var controls = new List<CachedControl>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var n in rawNodes)
        {
            bool interactive = n.Patterns.Length > 0 ||
                               n.ControlType is "Button" or "Edit" or "MenuItem" or "TabItem" or "CheckBox" or "RadioButton" or "ComboBox" or "ListItem" or "Hyperlink";
            if (!interactive) continue;
            if (string.IsNullOrWhiteSpace(n.Name) && string.IsNullOrWhiteSpace(n.AutomationId)) continue;

            string key = !string.IsNullOrWhiteSpace(n.AutomationId)
                ? $"{n.ControlType}:{n.AutomationId}"
                : $"{n.ControlType}:{n.Name}";
            if (!seen.Add(key)) continue;

            int relX = n.Width > 0 ? (n.X - winRect.Left) + (n.Width / 2) : 0;
            int relY = n.Height > 0 ? (n.Y - winRect.Top) + (n.Height / 2) : 0;
            string channel = n.Patterns.Contains("Value") ? "uia-value"
                : n.Patterns.Contains("Invoke") ? "uia-invoke"
                : n.Patterns.Contains("Toggle") ? "uia-toggle"
                : n.Patterns.Contains("Select") ? "uia-select"
                : "win32-postmessage";

            controls.Add(new CachedControl(
                key, n.ControlType, n.Name, n.AutomationId, n.Patterns,
                relX, relY, n.Width, n.Height, channel, 0));
        }

        // If the app is custom-drawn (few/no UIA controls) or OCR explicitly requested,
        // run Windows built-in offline OCR to index painted labels/buttons automatically!
        if (stage is not null && NativeOcrEngine.IsAvailable && (includeOcr || controls.Count <= 3))
        {
            using var bmp = stage.CaptureWindowBitmap(hwnd);
            if (bmp is not null)
            {
                var ocrBoxes = NativeOcrEngine.RecognizeBitmap(bmp);
                foreach (var box in ocrBoxes)
                {
                    string key = $"OcrText:{box.Text}@{box.RelX / 16},{box.RelY / 16}";
                    if (!seen.Add(key)) continue;
                    controls.Add(new CachedControl(
                        key, "OcrText", box.Text, string.Empty, ["OcrClick"],
                        box.RelX, box.RelY, box.Width, box.Height, "ocr-postmessage", 0));
                }
            }
        }

        var map = new AppSemanticMap
        {
            ProcessName = procName,
            UpdatedAtUtc = DateTime.UtcNow,
            Controls = controls
        };

        _cache[procName] = map;
        SaveToDisk(map);
        sw.Stop();
        ActivityLog.Record("AppMap", "learn", true, $"{procName}: indexed {controls.Count} controls (UIA+OCR) in {sw.ElapsedMilliseconds}ms");
        return (map, sw.ElapsedMilliseconds, false);
    }

    /// <summary>
    /// Universal zero-cloud-vision intent execution:
    /// 1) Match learned UIA controls (0 screenshots)
    /// 2) Auto-fallback to Windows native offline OCR for custom-drawn (zero-UIA) apps & cache result!
    /// </summary>
    public object FastAct(IntPtr hwnd, string intent, string action = "click", string? text = null, ComputerUseExecutor? cu = null, StageManager? stage = null)
    {
        var sw = Stopwatch.StartNew();
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return new { ok = false, message = "Invalid window handle." };

        var (map, _, fromCache) = LearnOrLoad(hwnd, forceRefresh: false, stage: stage, includeOcr: false);
        var match = FindBestControl(map, intent, action);

        // Self-healing: if not found in cache, refresh with native offline OCR enabled!
        if (match is null)
        {
            (map, _, fromCache) = LearnOrLoad(hwnd, forceRefresh: true, stage: stage, includeOcr: true);
            match = FindBestControl(map, intent, action);
        }

        if (match is null)
        {
            sw.Stop();
            return new
            {
                ok = false,
                elapsedMs = sw.ElapsedMilliseconds,
                message = $"No interactive control or OCR text matching '{intent}' found in {map.ProcessName} ({map.Controls.Count} indexed)."
            };
        }

        string act = (action ?? "click").Trim().ToLowerInvariant();
        if (match.ControlType == "OcrText" && cu is not null)
        {
            var ocrAct = act is "set_text" or "type"
                ? cu.Execute(new ComputerUseRequest(hwnd, "type", match.RelX, match.RelY, Text: text))
                : cu.Execute(new ComputerUseRequest(hwnd, "click", match.RelX, match.RelY));
            sw.Stop();
            ActivityLog.Record("AppMap-OCR", $"fast_{act}:{intent}", ocrAct.Ok, $"{map.ProcessName} OCR '{match.Name}' ({match.RelX},{match.RelY}) in {sw.ElapsedMilliseconds}ms");
            return new { ok = ocrAct.Ok, fromCache, elapsedMs = sw.ElapsedMilliseconds, channel = $"ocr+{ocrAct.Channel}", matched = match.Name, x = match.RelX, y = match.RelY, message = ocrAct.Message };
        }
        if (act is "set_text" or "type")
        {
            var r = BackgroundInteractor.SetText(hwnd, text ?? string.Empty,
                nameContains: string.IsNullOrWhiteSpace(match.Name) ? null : match.Name,
                automationId: string.IsNullOrWhiteSpace(match.AutomationId) ? null : match.AutomationId);
            if (!r.Ok && cu is not null && match.RelX > 0 && match.RelY > 0)
            {
                var fallback = cu.Execute(new ComputerUseRequest(hwnd, "type", match.RelX, match.RelY, Text: text));
                sw.Stop();
                ActivityLog.Record("AppMap", $"fast_type:{intent}", fallback.Ok, $"{map.ProcessName} '{match.Name}' ({sw.ElapsedMilliseconds}ms, 0 screenshots)");
                return new { ok = fallback.Ok, fromCache, elapsedMs = sw.ElapsedMilliseconds, channel = fallback.Channel, matched = match.Name, message = fallback.Message };
            }
            sw.Stop();
            ActivityLog.Record("AppMap", $"fast_type:{intent}", r.Ok, $"{map.ProcessName} '{match.Name}' ({sw.ElapsedMilliseconds}ms, 0 screenshots)");
            return new { ok = r.Ok, fromCache, elapsedMs = sw.ElapsedMilliseconds, channel = r.Channel, matched = match.Name, message = r.Message };
        }
        else
        {
            var r = BackgroundInteractor.ClickElement(hwnd,
                nameContains: string.IsNullOrWhiteSpace(match.Name) ? null : match.Name,
                automationId: string.IsNullOrWhiteSpace(match.AutomationId) ? null : match.AutomationId,
                relativeX: match.RelX > 0 ? match.RelX : null,
                relativeY: match.RelY > 0 ? match.RelY : null);
            sw.Stop();
            ActivityLog.Record("AppMap", $"fast_click:{intent}", r.Ok, $"{map.ProcessName} '{match.Name}' ({sw.ElapsedMilliseconds}ms, 0 screenshots)");
            return new { ok = r.Ok, fromCache, elapsedMs = sw.ElapsedMilliseconds, channel = r.Channel, matched = match.Name, automationId = match.AutomationId, message = r.Message };
        }
    }

    public List<object> ListLearnedApps()
    {
        var result = new List<object>();
        if (!Directory.Exists(MapDir)) return result;
        foreach (var file in Directory.GetFiles(MapDir, "*.json"))
        {
            try
            {
                var map = JsonSerializer.Deserialize<AppSemanticMap>(File.ReadAllText(file));
                if (map is not null)
                {
                    result.Add(new
                    {
                        processName = map.ProcessName,
                        controlCount = map.Controls.Count,
                        updatedAtUtc = map.UpdatedAtUtc
                    });
                }
            }
            catch { }
        }
        return result;
    }

    private static CachedControl? FindBestControl(AppSemanticMap map, string intent, string action)
    {
        if (string.IsNullOrWhiteSpace(intent)) return null;
        string q = intent.Trim().ToLowerInvariant();
        string[] tokens = q.Split([' ', '_', '-', '/', ','], StringSplitOptions.RemoveEmptyEntries);
        bool wantEdit = action.Equals("set_text", StringComparison.OrdinalIgnoreCase) || action.Equals("type", StringComparison.OrdinalIgnoreCase);

        CachedControl? best = null;
        int bestScore = 0;

        foreach (var c in map.Controls)
        {
            int score = 0;
            string name = c.Name.ToLowerInvariant();
            string id = c.AutomationId.ToLowerInvariant();

            if (name == q || id == q) score += 100;
            else if (name.Contains(q) || id.Contains(q)) score += 60;
            else
            {
                int matchedTokens = tokens.Count(t => name.Contains(t) || id.Contains(t));
                if (matchedTokens > 0) score += matchedTokens * 25;
            }

            if (score == 0) continue;

            if (wantEdit && (c.ControlType == "Edit" || c.Patterns.Contains("Value"))) score += 30;
            if (!wantEdit && (c.ControlType == "Button" || c.Patterns.Contains("Invoke"))) score += 15;

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return best;
    }

    private static AppSemanticMap? TryLoadFromDisk(string procName)
    {
        try
        {
            string safe = SanitizeName(procName);
            string path = Path.Combine(MapDir, $"{safe}.json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AppSemanticMap>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveToDisk(AppSemanticMap map)
    {
        try
        {
            Directory.CreateDirectory(MapDir);
            string safe = SanitizeName(map.ProcessName);
            File.WriteAllText(Path.Combine(MapDir, $"{safe}.json"), JsonSerializer.Serialize(map, JsonOpts));
        }
        catch { }
    }

    private static string SanitizeName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }
}
