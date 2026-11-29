using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GhostStage.Core;

namespace GhostStage.Engines;

internal sealed record ReflexConfig(
    string Mode = "fruit_ninja",         // "fruit_ninja" | "click_motion" | "watch_color"
    string Source = "cdp",               // "cdp" | "window"
    int CdpPort = 9222,
    string? TabId = null,
    long Hwnd = 0,
    int IntervalMs = 25,
    int MinChroma = 65,
    bool AvoidDarkBombs = true,
    int BombSafeRadius = 75,
    int SliceRadius = 60,
    int MaxDurationSeconds = 60,
    string? TargetHexColor = null,       // e.g. "#22C55E" for watch_color mode
    int ColorTolerance = 35,
    bool StopAfterFirstTrigger = true);

/// <summary>
/// System 1 millisecond local visual reflex loop (zero cloud LLM latency, zero mouse hijack).
/// System 2 (GPT/Codex/Antigravity/DeepSeek) configures the rule once; ReflexEngine runs at 20-30 FPS
/// locally using Bitmap.LockBits motion-diff + chroma blob clustering + dark-bomb avoidance.
/// </summary>
internal sealed class ReflexEngine : IDisposable
{
    private readonly BrowserCdpEngine _cdp;
    private readonly StageManager _stage;
    private readonly ComputerUseExecutor _cu;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private ReflexConfig? _activeConfig;

    private long _framesProcessed;
    private long _actionsTriggered;
    private long _bombsAvoided;
    private double _lastVisionMs;
    private double _lastActionMs;
    private string _lastStatus = "idle";

    public ReflexEngine(BrowserCdpEngine cdp, StageManager stage, ComputerUseExecutor cu)
    {
        _cdp = cdp;
        _stage = stage;
        _cu = cu;
    }

    public bool IsRunning => _loopTask is not null && !_loopTask.IsCompleted;

    public object GetStatus() => new
    {
        ok = true,
        running = IsRunning,
        mode = _activeConfig?.Mode ?? "none",
        source = _activeConfig?.Source ?? "none",
        framesProcessed = Interlocked.Read(ref _framesProcessed),
        actionsTriggered = Interlocked.Read(ref _actionsTriggered),
        bombsAvoided = Interlocked.Read(ref _bombsAvoided),
        lastVisionMs = Math.Round(_lastVisionMs, 2),
        lastActionMs = Math.Round(_lastActionMs, 2),
        lastStatus = _lastStatus
    };

    public async Task<object> StartAsync(ReflexConfig config)
    {
        Stop();

        string? wsUrl = null;
        if (config.Source.Equals("cdp", StringComparison.OrdinalIgnoreCase))
        {
            var tabs = await _cdp.TryListTabsAsync(config.CdpPort);
            if (tabs is null || tabs.Count == 0)
                return new { ok = false, message = $"No CDP browser tabs found on port {config.CdpPort}." };
            CdpTabInfo? tab;
            if (string.IsNullOrWhiteSpace(config.TabId))
            {
                tab = tabs[0];
            }
            else
            {
                tab = tabs.FirstOrDefault(t => t.Id == config.TabId);
                if (tab is null)
                    return new { ok = false, message = $"Requested tabId '{config.TabId}' was not found on CDP port {config.CdpPort}. Refusing to fall back to another tab." };
            }
            wsUrl = tab.WebSocketDebuggerUrl;
        }
        else if (config.Hwnd == 0)
        {
            return new { ok = false, message = "Missing hwnd for window reflex source." };
        }

        _activeConfig = config;
        Interlocked.Exchange(ref _framesProcessed, 0);
        Interlocked.Exchange(ref _actionsTriggered, 0);
        Interlocked.Exchange(ref _bombsAvoided, 0);
        _lastVisionMs = 0;
        _lastActionMs = 0;
        _lastStatus = "running";

        _cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(config.MaxDurationSeconds, 1, 600)));
        var ct = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(config, wsUrl, ct), ct);

        return new
        {
            ok = true,
            message = $"System 1 ReflexEngine started (mode={config.Mode}, source={config.Source}, maxDuration={config.MaxDurationSeconds}s).",
            config.Mode,
            config.Source
        };
    }

    public object Stop()
    {
        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { }
            try { _loopTask?.Wait(1000); } catch { }
            _cts.Dispose();
            _cts = null;
        }
        _loopTask = null;
        _lastStatus = "stopped";
        return GetStatus();
    }

    private async Task RunLoopAsync(ReflexConfig cfg, string? wsUrl, CancellationToken ct)
    {
        byte[]? prevPixels = null;
        int prevW = 0, prevH = 0;
        double dpr = 1.0;
        Rectangle? roiBmp = null;

        if (cfg.Source.Equals("cdp", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(wsUrl))
        {
            (dpr, roiBmp) = await DetectCdpViewportAndGameRoiAsync(wsUrl, ct);
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                using Bitmap? bmp = await CaptureFrameAsync(cfg, wsUrl, ct);
                if (bmp is null)
                {
                    await Task.Delay(50, ct);
                    continue;
                }

                var swVision = Stopwatch.StartNew();
                List<Point> targets;
                List<Point> bombs;
                byte[] curPixels;

                if (cfg.Mode.Equals("watch_color", StringComparison.OrdinalIgnoreCase))
                {
                    (targets, curPixels) = DetectTargetColor(bmp, cfg);
                    bombs = [];
                }
                else
                {
                    (targets, bombs, curPixels) = DetectMovingTargets(bmp, prevPixels, prevW, prevH, cfg, roiBmp);
                }

                prevPixels = curPixels;
                prevW = bmp.Width;
                prevH = bmp.Height;
                swVision.Stop();
                _lastVisionMs = swVision.Elapsed.TotalMilliseconds;
                Interlocked.Increment(ref _framesProcessed);

                if (targets.Count > 0)
                {
                    int executedThisFrame = 0;
                    foreach (var t in targets)
                    {
                        if (executedThisFrame >= 2) break;
                        if (cfg.AvoidDarkBombs && bombs.Count > 0 && IsNearAnyBomb(t, bombs, cfg.BombSafeRadius))
                        {
                            Interlocked.Increment(ref _bombsAvoided);
                            continue;
                        }

                        var swAct = Stopwatch.StartNew();
                        await ExecuteReflexActionAsync(cfg, wsUrl, t.X, t.Y, bmp.Width, bmp.Height, dpr, ct);
                        swAct.Stop();
                        _lastActionMs = swAct.Elapsed.TotalMilliseconds;
                        Interlocked.Increment(ref _actionsTriggered);
                        executedThisFrame++;

                        if (cfg.Mode.Equals("watch_color", StringComparison.OrdinalIgnoreCase) && cfg.StopAfterFirstTrigger)
                        {
                            ActivityLog.Record("Reflex", "watch_color_hit", true, $"Matched {cfg.TargetHexColor} at ({t.X},{t.Y}) in {_lastVisionMs:F1}ms");
                            _lastStatus = "triggered";
                            return;
                        }
                    }
                }

                if (cfg.IntervalMs > 0)
                    await Task.Delay(cfg.IntervalMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            _lastStatus = "completed";
        }
        catch (Exception ex)
        {
            _lastStatus = $"error: {ex.Message}";
        }
    }

    private async Task<(double dpr, Rectangle? roiBmp)> DetectCdpViewportAndGameRoiAsync(string wsUrl, CancellationToken ct)
    {
        try
        {
            const string js = """
                (() => {
                  const dpr = window.devicePixelRatio || 1;
                  let best = null;
                  let bestArea = 0;
                  const els = [...document.querySelectorAll('canvas, iframe')];
                  for (const el of els) {
                    const r = el.getBoundingClientRect();
                    if (r.width >= 200 && r.height >= 200 && r.bottom > 0 && r.right > 0 && r.left < window.innerWidth && r.top < window.innerHeight) {
                      const area = r.width * r.height;
                      if (area > bestArea) {
                        bestArea = area;
                        best = { x: Math.max(0, r.left), y: Math.max(0, r.top), w: Math.min(window.innerWidth - Math.max(0, r.left), r.width), h: Math.min(window.innerHeight - Math.max(0, r.top), r.height) };
                      }
                    }
                  }
                  return JSON.stringify({ dpr, best });
                })()
                """;
            var res = await _cdp.SendCommandAsync(wsUrl, "Runtime.evaluate", new { expression = js, returnByValue = true }, ct);
            if (res.TryGetProperty("result", out var rEl) && rEl.TryGetProperty("value", out var vEl) && vEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(vEl.GetString()!);
                double dpr = doc.RootElement.TryGetProperty("dpr", out var dEl) ? Math.Clamp(dEl.GetDouble(), 0.5, 4.0) : 1.0;
                Rectangle? roi = null;
                if (doc.RootElement.TryGetProperty("best", out var bEl) && bEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    int rx = (int)Math.Round(bEl.GetProperty("x").GetDouble() * dpr);
                    int ry = (int)Math.Round(bEl.GetProperty("y").GetDouble() * dpr);
                    int rw = (int)Math.Round(bEl.GetProperty("w").GetDouble() * dpr);
                    int rh = (int)Math.Round(bEl.GetProperty("h").GetDouble() * dpr);
                    if (rw >= 150 && rh >= 150)
                        roi = new Rectangle(rx, ry, rw, rh);
                }
                ActivityLog.Record("Reflex", "cdp_calibrate", true, $"dpr={dpr:F2}, roi={(roi.HasValue ? $"{roi.Value.X},{roi.Value.Y},{roi.Value.Width}x{roi.Value.Height}" : "full")}");
                return (dpr, roi);
            }
        }
        catch { }
        return (1.0, null);
    }

    private async Task<Bitmap?> CaptureFrameAsync(ReflexConfig cfg, string? wsUrl, CancellationToken ct)
    {
        if (cfg.Source.Equals("cdp", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(wsUrl))
        {
            byte[]? bytes = await _cdp.CaptureScreenshotBytesAsync(wsUrl, jpegFast: true, ct);
            if (bytes is null || bytes.Length == 0) return null;
            using var ms = new MemoryStream(bytes);
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }

        return _stage.CaptureWindowBitmap(new IntPtr(cfg.Hwnd));
    }

    private async Task ExecuteReflexActionAsync(
        ReflexConfig cfg,
        string? wsUrl,
        int cx,
        int cy,
        int w,
        int h,
        double dpr,
        CancellationToken ct)
    {
        bool isClickMode = cfg.Mode.Equals("click_motion", StringComparison.OrdinalIgnoreCase) ||
                           cfg.Mode.Equals("watch_color", StringComparison.OrdinalIgnoreCase);

        if (cfg.Source.Equals("cdp", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(wsUrl))
        {
            // Convert physical screenshot coordinates to CSS viewport coordinates for CDP Input!
            int cssW = Math.Max(10, (int)Math.Round(w / dpr));
            int cssH = Math.Max(10, (int)Math.Round(h / dpr));
            int cssX = Math.Clamp((int)Math.Round(cx / dpr), 4, cssW - 5);
            int cssY = Math.Clamp((int)Math.Round(cy / dpr), 4, cssH - 5);

            if (isClickMode)
            {
                await _cdp.SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = cssX, y = cssY }, ct);
                await _cdp.SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mousePressed", x = cssX, y = cssY, button = "left", clickCount = 1 }, ct);
                await _cdp.SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mouseReleased", x = cssX, y = cssY, button = "left", clickCount = 1 }, ct);
            }
            else
            {
                int r = Math.Max(55, (int)Math.Round(cfg.SliceRadius / dpr));
                int sx = Math.Clamp(cssX - r, 4, cssW - 5);
                int sy = Math.Clamp(cssY + (int)(r * 0.65), 4, cssH - 5);
                int ex = Math.Clamp(cssX + r, 4, cssW - 5);
                int ey = Math.Clamp(cssY - (int)(r * 0.65), 4, cssH - 5);
                // 8 steps * 4ms (~35-45ms swipe) guarantees 60fps H5 game engines register the blade collision
                await _cdp.FastSliceAsync(wsUrl, sx, sy, ex, ey, steps: 8, stepDelayMs: 4, ct);
            }
        }
        else
        {
            int r = cfg.SliceRadius;
            int sx = Math.Clamp(cx - r, 4, w - 5);
            int sy = Math.Clamp(cy + (int)(r * 0.65), 4, h - 5);
            int ex = Math.Clamp(cx + r, 4, w - 5);
            int ey = Math.Clamp(cy - (int)(r * 0.65), 4, h - 5);
            var hwnd = new IntPtr(cfg.Hwnd);
            if (isClickMode)
                _cu.Execute(new ComputerUseRequest(hwnd, "click", cx, cy));
            else
                _cu.Execute(new ComputerUseRequest(hwnd, "drag", sx, sy, ex, ey, Steps: 6, DurationMs: 40));
        }
    }

    private static (List<Point> targets, List<Point> bombs, byte[] pixels) DetectMovingTargets(
        Bitmap bmp,
        byte[]? prevPixels,
        int prevW,
        int prevH,
        ReflexConfig cfg,
        Rectangle? roiBmp = null)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        int stride = data.Stride;
        int byteCount = stride * h;
        byte[] cur = new byte[byteCount];
        Marshal.Copy(data.Scan0, cur, 0, byteCount);
        bmp.UnlockBits(data);

        var targets = new List<Point>();
        var bombs = new List<Point>();

        if (prevPixels is null || prevW != w || prevH != h || prevPixels.Length != cur.Length)
            return (targets, bombs, cur);

        const int cell = 28;
        int cols = (w / cell) + 1;
        int rows = (h / cell) + 1;
        int[] targetHits = new int[cols * rows];
        int[] bombHits = new int[cols * rows];

        // Sub-sample every 4 pixels -> scans 1280x720 in ~1.5-2.5ms
        const int step = 4;
        int minChroma = cfg.MinChroma;

        int minX = roiBmp.HasValue ? Math.Clamp(roiBmp.Value.Left + 8, 8, w - 16) : 8;
        int maxX = roiBmp.HasValue ? Math.Clamp(roiBmp.Value.Right - 8, minX + 8, w - 8) : w - 8;
        int minY = roiBmp.HasValue ? Math.Clamp(roiBmp.Value.Top + 8, 8, h - 16) : 8;
        int maxY = roiBmp.HasValue ? Math.Clamp(roiBmp.Value.Bottom - 8, minY + 8, h - 8) : h - 8;

        for (int y = minY; y < maxY; y += step)
        {
            int rowOff = y * stride;
            for (int x = minX; x < maxX; x += step)
            {
                int idx = rowOff + x * 3;
                int b = cur[idx];
                int g = cur[idx + 1];
                int r = cur[idx + 2];

                int diff = Math.Abs(b - prevPixels[idx]) + Math.Abs(g - prevPixels[idx + 1]) + Math.Abs(r - prevPixels[idx + 2]);
                if (diff < 45) continue; // Static background pixel -> ignore

                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                int chroma = maxC - minC;
                int luma = (r + g + b) / 3;

                int cellIdx = (y / cell) * cols + (x / cell);
                if (chroma >= minChroma && luma >= 50)
                {
                    targetHits[cellIdx]++;
                }
                else if (cfg.AvoidDarkBombs && luma <= 45 && chroma <= 28)
                {
                    bombHits[cellIdx]++;
                }
            }
        }

        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int idx = cy * cols + cx;
                if (bombHits[idx] >= 6)
                    bombs.Add(new Point(cx * cell + cell / 2, cy * cell + cell / 2));
            }
        }

        // Rank target cells by hit density and apply non-maximum suppression (65px spacing)
        var candidates = new List<(int hits, int px, int py)>();
        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int hits = targetHits[cy * cols + cx];
                if (hits >= 5)
                    candidates.Add((hits, cx * cell + cell / 2, cy * cell + cell / 2));
            }
        }

        foreach (var c in candidates.OrderByDescending(x => x.hits))
        {
            bool tooClose = targets.Any(existing =>
            {
                int dx = existing.X - c.px;
                int dy = existing.Y - c.py;
                return (dx * dx + dy * dy) < (65 * 65);
            });
            if (!tooClose)
                targets.Add(new Point(c.px, c.py));
            if (targets.Count >= 4) break;
        }

        return (targets, bombs, cur);
    }

    private static (List<Point> targets, byte[] pixels) DetectTargetColor(Bitmap bmp, ReflexConfig cfg)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        int stride = data.Stride;
        byte[] cur = new byte[stride * h];
        Marshal.Copy(data.Scan0, cur, 0, cur.Length);
        bmp.UnlockBits(data);

        var targets = new List<Point>();
        if (!TryParseHexColor(cfg.TargetHexColor, out int tr, out int tg, out int tb))
            return (targets, cur);

        int tol = Math.Clamp(cfg.ColorTolerance, 5, 120);
        const int cell = 24;
        int cols = (w / cell) + 1;
        int rows = (h / cell) + 1;
        int[] hits = new int[cols * rows];
        const int step = 4;

        for (int y = 4; y < h - 4; y += step)
        {
            int rowOff = y * stride;
            for (int x = 4; x < w - 4; x += step)
            {
                int idx = rowOff + x * 3;
                if (Math.Abs(cur[idx] - tb) <= tol &&
                    Math.Abs(cur[idx + 1] - tg) <= tol &&
                    Math.Abs(cur[idx + 2] - tr) <= tol)
                {
                    hits[(y / cell) * cols + (x / cell)]++;
                }
            }
        }

        int bestHits = 0, bestX = 0, bestY = 0;
        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int c = hits[cy * cols + cx];
                if (c > bestHits)
                {
                    bestHits = c;
                    bestX = cx * cell + cell / 2;
                    bestY = cy * cell + cell / 2;
                }
            }
        }

        if (bestHits >= 4)
            targets.Add(new Point(bestX, bestY));

        return (targets, cur);
    }

    private static bool TryParseHexColor(string? hex, out int r, out int g, out int b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length != 6) return false;
        return int.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out r) &&
               int.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out g) &&
               int.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    private static bool IsNearAnyBomb(Point target, List<Point> bombs, int safeRadius)
    {
        int r2 = safeRadius * safeRadius;
        foreach (var b in bombs)
        {
            int dx = target.X - b.X;
            int dy = target.Y - b.Y;
            if (dx * dx + dy * dy <= r2) return true;
        }
        return false;
    }

    public void Dispose()
    {
        Stop();
    }
}
