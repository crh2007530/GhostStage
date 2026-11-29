using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace GhostStage.Engines;

internal sealed record CdpTabInfo(string Id, string Title, string Url, string WebSocketDebuggerUrl);

/// <summary>
/// Pure .NET 9 native Chrome/Edge DevTools Protocol (CDP) engine with persistent WebSocket pooling.
/// Reuses live WebSockets per tab so slice/click latency drops from ~216ms down to ~20-40ms.
/// </summary>
internal sealed class BrowserCdpEngine : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, PooledSocket> _pool = new();
    private int _cmdId;

    private sealed class PooledSocket : IDisposable
    {
        public ClientWebSocket Socket { get; set; } = new();
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public void Dispose()
        {
            try { Socket.Dispose(); } catch { }
            Gate.Dispose();
        }
    }

    public static string? FindBrowserExecutable(string browser = "chrome")
    {
        var candidates = browser.Equals("edge", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
            }
            : new[]
            {
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
            };

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<(bool ok, string message, int port)> LaunchDebugBrowserAsync(
        string browser = "chrome",
        int port = 9222,
        string? startUrl = null,
        bool headless = false)
    {
        var existing = await TryListTabsAsync(port);
        if (existing is not null)
            return (true, $"Connected to existing CDP browser on port {port} ({existing.Count} tabs).", port);

        string? exe = FindBrowserExecutable(browser) ?? FindBrowserExecutable(browser == "chrome" ? "edge" : "chrome");
        if (exe is null)
            return (false, "Neither Chrome nor Edge executable was found on this machine.", port);

        string profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GhostStage",
            $"BrowserProfile_{port}");
        Directory.CreateDirectory(profileDir);

        var args = new List<string>
        {
            $"--remote-debugging-port={port}",
            $"--user-data-dir=\"{profileDir}\"",
            "--no-first-run",
            "--no-default-browser-check",
            "--window-size=1280,820"
        };
        if (headless)
            args.Add("--headless=new");
        if (!string.IsNullOrWhiteSpace(startUrl))
            args.Add($"\"{startUrl}\"");

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(" ", args),
            UseShellExecute = false
        });

        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(250);
            var tabs = await TryListTabsAsync(port);
            if (tabs is not null)
                return (true, $"Launched {Path.GetFileName(exe)} with CDP on port {port} (headless={headless}).", port);
        }

        return (false, $"Browser launched but CDP port {port} did not respond in time.", port);
    }

    public async Task<List<CdpTabInfo>?> TryListTabsAsync(int port = 9222)
    {
        try
        {
            string json = await _http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
            using var doc = JsonDocument.Parse(json);
            var tabs = new List<CdpTabInfo>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string type = el.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                if (type != "page") continue;
                string ws = el.TryGetProperty("webSocketDebuggerUrl", out var w) ? w.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(ws)) continue;
                tabs.Add(new CdpTabInfo(
                    el.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    el.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "",
                    el.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                    ws));
            }
            return tabs;
        }
        catch
        {
            return null;
        }
    }

    public async Task<JsonElement> SendCommandAsync(string wsUrl, string method, object? parameters = null, CancellationToken ct = default)
    {
        var entry = _pool.GetOrAdd(wsUrl, _ => new PooledSocket());
        await entry.Gate.WaitAsync(ct);
        try
        {
            if (entry.Socket.State != WebSocketState.Open)
            {
                try { entry.Socket.Dispose(); } catch { }
                entry.Socket = new ClientWebSocket();
                await entry.Socket.ConnectAsync(new Uri(wsUrl), ct);
            }

            return await SendOverOpenSocketAsync(entry.Socket, method, parameters, ct);
        }
        catch
        {
            // One automatic reconnect retry on stale socket
            try { entry.Socket.Dispose(); } catch { }
            entry.Socket = new ClientWebSocket();
            await entry.Socket.ConnectAsync(new Uri(wsUrl), ct);
            return await SendOverOpenSocketAsync(entry.Socket, method, parameters, ct);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private async Task<JsonElement> SendOverOpenSocketAsync(
        ClientWebSocket ws,
        string method,
        object? parameters,
        CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _cmdId);
        string reqJson = JsonSerializer.Serialize(new { id, method, @params = parameters ?? new { } });
        byte[] sendBuf = Encoding.UTF8.GetBytes(reqJson);
        await ws.SendAsync(sendBuf, WebSocketMessageType.Text, true, ct);

        var recvBuf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recvBuf, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("CDP WebSocket closed.");
                ms.Write(recvBuf, 0, result.Count);
            } while (!result.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetInt32() == id)
            {
                if (doc.RootElement.TryGetProperty("error", out var err))
                    throw new InvalidOperationException($"CDP error: {err.GetRawText()}");
                return doc.RootElement.TryGetProperty("result", out var res)
                    ? res.Clone()
                    : JsonDocument.Parse("{}").RootElement.Clone();
            }
        }

        throw new InvalidOperationException("CDP command did not receive a response.");
    }

    public async Task FastSliceAsync(string wsUrl, int sx, int sy, int ex, int ey, int steps = 5, int stepDelayMs = 3, CancellationToken ct = default)
    {
        int n = Math.Clamp(steps, 2, 20);
        await SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = sx, y = sy }, ct);
        await SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mousePressed", x = sx, y = sy, button = "left", clickCount = 1 }, ct);
        for (int i = 1; i <= n; i++)
        {
            int mx = sx + ((ex - sx) * i / n);
            int my = sy + ((ey - sy) * i / n);
            await SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = mx, y = my, buttons = 1 }, ct);
            if (stepDelayMs > 0) await Task.Delay(stepDelayMs, ct);
        }
        await SendCommandAsync(wsUrl, "Input.dispatchMouseEvent", new { type = "mouseReleased", x = ex, y = ey, button = "left", clickCount = 1 }, ct);
    }

    public async Task<byte[]?> CaptureScreenshotBytesAsync(string wsUrl, bool jpegFast = false, CancellationToken ct = default)
    {
        object param = jpegFast
            ? new { format = "jpeg", quality = 65 }
            : new { format = "png" };
        var res = await SendCommandAsync(wsUrl, "Page.captureScreenshot", param, ct);
        string b64 = res.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
        return string.IsNullOrEmpty(b64) ? null : Convert.FromBase64String(b64);
    }

    public async Task<object> ExecuteActionAsync(
        int port,
        string action,
        string? tabId = null,
        string? url = null,
        int? x = null,
        int? y = null,
        int? endX = null,
        int? endY = null,
        int? steps = null,
        string? text = null,
        int? scrollY = null,
        string? js = null,
        string button = "left")
    {
        var tabs = await TryListTabsAsync(port);
        if (tabs is null || tabs.Count == 0)
            return new { ok = false, message = $"No CDP browser tabs found on port {port}. Call action='launch' first." };

        CdpTabInfo? tab;
        if (string.IsNullOrWhiteSpace(tabId))
        {
            tab = tabs[0];
        }
        else
        {
            tab = tabs.FirstOrDefault(t => t.Id == tabId);
            if (tab is null)
                return new { ok = false, message = $"Requested tabId '{tabId}' was not found on CDP port {port}. Refusing to fall back to another tab." };
        }

        string act = action.Trim().ToLowerInvariant();
        switch (act)
        {
            case "navigate":
            {
                if (string.IsNullOrWhiteSpace(url)) return new { ok = false, message = "Missing url." };
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Page.navigate", new { url });
                await Task.Delay(400);
                return new { ok = true, channel = "cdp-pooled", tabId = tab.Id, url };
            }
            case "click":
            {
                int cx = x ?? 0, cy = y ?? 0;
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = cx, y = cy });
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Input.dispatchMouseEvent", new { type = "mousePressed", x = cx, y = cy, button, clickCount = 1 });
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Input.dispatchMouseEvent", new { type = "mouseReleased", x = cx, y = cy, button, clickCount = 1 });
                return new { ok = true, channel = "cdp-pooled-mouse", message = $"CDP clicked ({cx},{cy}) silently." };
            }
            case "drag":
            {
                int sx = x ?? 0, sy = y ?? 0, ex = endX ?? sx, ey = endY ?? sy;
                await FastSliceAsync(tab.WebSocketDebuggerUrl, sx, sy, ex, ey, steps ?? 6, stepDelayMs: 4);
                return new { ok = true, channel = "cdp-pooled-drag", message = $"CDP dragged ({sx},{sy})->({ex},{ey}) silently." };
            }
            case "type":
            {
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Input.insertText", new { text = text ?? string.Empty });
                return new { ok = true, channel = "cdp-pooled-insertText", message = $"Inserted {(text ?? "").Length} chars silently." };
            }
            case "scroll":
            {
                int cx = x ?? 400, cy = y ?? 400;
                int dy = (scrollY ?? 3) * 120;
                await SendCommandAsync(tab.WebSocketDebuggerUrl, "Input.dispatchMouseEvent", new { type = "mouseWheel", x = cx, y = cy, deltaX = 0, deltaY = dy });
                return new { ok = true, channel = "cdp-pooled-wheel", message = $"Scrolled deltaY={dy} silently." };
            }
            case "eval":
            {
                var res = await SendCommandAsync(tab.WebSocketDebuggerUrl, "Runtime.evaluate", new { expression = js ?? "document.title", returnByValue = true });
                object? val = null;
                if (res.TryGetProperty("result", out var rEl) && rEl.TryGetProperty("value", out var vEl))
                    val = vEl.Clone();
                return new { ok = true, channel = "cdp-pooled-eval", value = val };
            }
            case "screenshot":
            {
                var bytes = await CaptureScreenshotBytesAsync(tab.WebSocketDebuggerUrl, jpegFast: false);
                string b64 = bytes is not null ? Convert.ToBase64String(bytes) : "";
                return new { ok = true, channel = "cdp-pooled-screenshot", mimeType = "image/png", screenshotBase64 = b64 };
            }
            default:
                return new { ok = false, message = $"Unknown CDP browser action: {action}" };
        }
    }

    public void Dispose()
    {
        foreach (var kv in _pool)
            kv.Value.Dispose();
        _pool.Clear();
        _http.Dispose();
    }
}
