using System.Net;
using System.Text;
using System.Text.Json;
using GhostStage.Core;
using GhostStage.Engines;
using GhostStage.Native;

namespace GhostStage.Server;

/// <summary>
/// Local HTTP REST + MCP JSON-RPC 2.0 server (127.0.0.1 only).
/// Allows any AI agent or local script to stage, inspect (UIA/vision), interact, and recall windows without disturbing the user.
/// </summary>
internal sealed class LocalApiServer : IDisposable
{
    private readonly StageManager _stage;
    private readonly ComputerUseExecutor _computerUse = new();
    private readonly BrowserCdpEngine _browserCdp = new();
    private readonly AppMapEngine _appMap = new();
    private readonly ReflexEngine _reflex;
    private readonly WorkflowPipelineEngine _pipeline;
    private readonly int _port;
    private readonly Func<Func<object?>, object?> _uiInvoke;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public LocalApiServer(StageManager stage, int port, Func<Func<object?>, object?> uiInvoke)
    {
        _stage = stage;
        _reflex = new ReflexEngine(_browserCdp, _stage, _computerUse);
        _pipeline = new WorkflowPipelineEngine(_stage, _browserCdp);
        _port = port;
        _uiInvoke = uiInvoke;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public void StopReflex() => _reflex.Stop();

    public async Task LaunchDefaultCdpBrowserAsync()
    {
        var r = await _browserCdp.LaunchDebugBrowserAsync("chrome", 9222, "about:blank", headless: false);
        ActivityLog.Record("BrowserCDP", "launch", r.ok, r.message);
    }

    public void Start()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("GHOSTSTAGE_NO_AUTH"), "1", StringComparison.Ordinal))
            LocalAuthToken.InitializeNewToken();
        _listener.Start();
        _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            // 1) Cross-origin CSRF guard: reject requests sent from external web pages in a browser
            string? origin = req.Headers["Origin"];
            if (!string.IsNullOrWhiteSpace(origin) && !IsTrustedLocalOrigin(origin))
            {
                await WriteJsonAsync(res, 403, new { ok = false, message = $"Blocked cross-origin request from '{origin}'." });
                return;
            }

            string path = req.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(path)) path = "/";

            // 2) Local Bearer Token auth gate: all endpoints except /health require the user-scoped local token
            if (path != "/health" && !LocalAuthToken.Validate(req.Headers["Authorization"]))
            {
                await WriteJsonAsync(res, 401, new { ok = false, message = "Unauthorized. Supply 'Authorization: Bearer <token>' from %LocalAppData%\\GhostStage\\auth.token." });
                return;
            }

            // 3) Unified Panic Stop gate: when panic-locked, block ALL state-mutating POST routes
            if (_stage.PanicLocked && req.HttpMethod == "POST" &&
                path is not "/panic" and not "/reflex/stop" and not "/recall" and not "/mcp")
            {
                await WriteJsonAsync(res, 423, new { ok = false, panicLocked = true, message = "GhostStage is panic-locked. Unlock locally via Ctrl+Alt+Esc or the Tray Control Panel." });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/health")
            {
                await WriteJsonAsync(res, 200, new
                {
                    status = "ok",
                    version = "3.3.0",
                    authRequired = !string.IsNullOrEmpty(LocalAuthToken.CurrentToken),
                    aclRestricted = LocalAuthToken.AclRestricted,
                    aclWarning = LocalAuthToken.AclWarning,
                    mobilePort = _port + 1,
                    mobileLanIp = MobileRemoteServer.GetBestLanIp(),
                    port = _port,
                    nativeOcrAvailable = NativeOcrEngine.IsAvailable,
                    firewallEnabled = _stage.FirewallEnabled,
                    panicLocked = _stage.PanicLocked,
                    monitorCount = _stage.MonitorCount,
                    hasSecondaryMonitor = _stage.HasSecondaryMonitor,
                    stagedCount = _stage.ListStagedWindows().Count,
                    activeTaskCount = TaskProgressTracker.ListActive().Count,
                    learnedAppCount = _appMap.ListLearnedApps().Count,
                    blockedFocusSteals = _stage.TotalBlockedFocusSteals,
                    preventedMinimizes = _stage.TotalPreventedMinimizes,
                    userIdleMs = Win32.GetUserIdleMilliseconds(),
                    backupCount = FileTimeMachine.ListBackups().Count,
                    reflexRunning = _reflex.IsRunning,
                    lastUserForeground = _stage.LastUserForeground.ToInt64()
                });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/windows")
            {
                await WriteJsonAsync(res, 200, new { windows = _stage.ListDesktopWindows() });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/staged")
            {
                var list = _stage.ListStagedWindows().Select(w => new
                {
                    hwnd = w.Hwnd.ToInt64(),
                    title = w.Title,
                    processName = w.ProcessName,
                    processId = w.ProcessId,
                    originalRect = new { w.OriginalRect.Left, w.OriginalRect.Top, w.OriginalRect.Width, w.OriginalRect.Height },
                    stagedX = w.StagedPosition.X,
                    stagedY = w.StagedPosition.Y,
                    blockedFocusSteals = w.BlockedFocusSteals,
                    preventedMinimizes = w.PreventedMinimizes
                });
                await WriteJsonAsync(res, 200, new { staged = list });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/stage")
            {
                using var doc = await ReadJsonBodyAsync(req);
                IntPtr hwnd = ResolveTargetHwnd(doc.RootElement);
                var result = ((bool ok, string message, StagedWindow? window))_uiInvoke(() => _stage.StageWindow(hwnd))!;
                await WriteJsonAsync(res, result.ok ? 200 : 400, new
                {
                    ok = result.ok,
                    message = result.message,
                    hwnd = result.window?.Hwnd.ToInt64() ?? hwnd.ToInt64(),
                    title = result.window?.Title,
                    stagedX = result.window?.StagedPosition.X,
                    stagedY = result.window?.StagedPosition.Y
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/recall")
            {
                using var doc = await ReadJsonBodyAsync(req);
                bool all = doc.RootElement.TryGetProperty("all", out var allEl) && allEl.GetBoolean();
                if (all)
                {
                    _uiInvoke(() => { _stage.RecallAll(); return null; });
                    await WriteJsonAsync(res, 200, new { ok = true, message = "All windows recalled." });
                    return;
                }

                IntPtr hwnd = ResolveTargetHwnd(doc.RootElement);
                bool activate = !doc.RootElement.TryGetProperty("activate", out var actEl) || actEl.GetBoolean();
                var result = ((bool ok, string message))_uiInvoke(() => _stage.RecallWindow(hwnd, activate))!;
                await WriteJsonAsync(res, result.ok ? 200 : 400, new { ok = result.ok, message = result.message });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/uia")
            {
                string? hwndStr = req.QueryString["hwnd"];
                if (!long.TryParse(hwndStr, out long hwndVal))
                {
                    await WriteJsonAsync(res, 400, new { ok = false, message = "Missing or invalid hwnd query parameter." });
                    return;
                }

                int maxDepth = int.TryParse(req.QueryString["maxDepth"], out int d) ? Math.Clamp(d, 1, 10) : 5;
                int maxNodes = int.TryParse(req.QueryString["maxNodes"], out int n) ? Math.Clamp(n, 10, 400) : 120;
                var nodes = BackgroundInteractor.InspectTree(new IntPtr(hwndVal), maxDepth, maxNodes);
                await WriteJsonAsync(res, 200, new { ok = true, hwnd = hwndVal, count = nodes.Count, nodes });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/act")
            {
                using var doc = await ReadJsonBodyAsync(req);
                var result = ExecuteBackgroundAction(doc.RootElement);
                await WriteJsonAsync(res, result.Ok ? 200 : 400, result);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/computer-use")
            {
                using var doc = await ReadJsonBodyAsync(req);
                var payload = ExecuteComputerUseJson(doc.RootElement);
                await WriteJsonAsync(res, payload.statusCode, payload.body);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/browser")
            {
                using var doc = await ReadJsonBodyAsync(req);
                var body = await ExecuteBrowserJsonAsync(doc.RootElement);
                await WriteJsonAsync(res, 200, body);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/wps/excel")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteWpsExcelJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/wps/word")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteWpsWordJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/solidworks")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteSolidWorksJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/photoshop")
            {
                if (!string.Equals(Environment.GetEnvironmentVariable("GHOSTSTAGE_ENABLE_PHOTOSHOP"), "1", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(res, 403, new { ok = false, message = "Photoshop script route is disabled by default. Set GHOSTSTAGE_ENABLE_PHOTOSHOP=1 to enable." });
                    return;
                }
                using var doc = await ReadJsonBodyAsync(req);
                string script = doc.RootElement.TryGetProperty("script", out var s) ? s.GetString() ?? "" : "";
                await WriteJsonAsync(res, 200, SolidWorksComEngine.ExecutePhotoshopScript(script));
                return;
            }

            if (req.HttpMethod == "GET" && path == "/backups")
            {
                await WriteJsonAsync(res, 200, new { ok = true, backups = FileTimeMachine.ListBackups() });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/backups/restore")
            {
                using var doc = await ReadJsonBodyAsync(req);
                string? id = doc.RootElement.TryGetProperty("backupId", out var b) ? b.GetString() : null;
                var r = FileTimeMachine.Restore(id);
                await WriteJsonAsync(res, r.ok ? 200 : 400, new { r.ok, r.message, r.restoredPath });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/reflex/start")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, await StartReflexJsonAsync(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/reflex/stop")
            {
                await WriteJsonAsync(res, 200, _reflex.Stop());
                return;
            }

            if (req.HttpMethod == "GET" && path == "/reflex/status")
            {
                await WriteJsonAsync(res, 200, _reflex.GetStatus());
                return;
            }

            if (req.HttpMethod == "GET" && path == "/logs")
            {
                await WriteJsonAsync(res, 200, new { ok = true, logs = ActivityLog.Snapshot(100) });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/panic")
            {
                using var doc = await ReadJsonBodyAsync(req);
                string act = doc.RootElement.TryGetProperty("action", out var a) ? (a.GetString() ?? "stop").ToLowerInvariant() : "stop";
                if (act == "unlock" || act == "clear")
                {
                    await WriteJsonAsync(res, 403, new { ok = false, panicLocked = _stage.PanicLocked, message = "HTTP unlock is disabled for safety. Unlock locally via Ctrl+Alt+Esc or the Tray Control Panel." });
                }
                else
                {
                    _reflex.Stop();
                    _uiInvoke(() => { _stage.TriggerPanicStop(); return null; });
                    await WriteJsonAsync(res, 200, new { ok = true, panicLocked = true, message = "Emergency stop triggered." });
                }
                return;
            }

            if (req.HttpMethod == "POST" && path == "/keil/build")
            {
                if (_stage.PanicLocked) { await WriteJsonAsync(res, 423, new { ok = false, message = "GhostStage is panic-locked." }); return; }
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteKeilJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/proteus")
            {
                if (_stage.PanicLocked) { await WriteJsonAsync(res, 423, new { ok = false, message = "GhostStage is panic-locked." }); return; }
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteProteusJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/smart")
            {
                if (_stage.PanicLocked) { await WriteJsonAsync(res, 423, new { ok = false, message = "GhostStage is panic-locked." }); return; }
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, await ExecuteSmartDispatchAsync(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/appmap/learn")
            {
                using var doc = await ReadJsonBodyAsync(req);
                IntPtr hwnd = ResolveTargetHwnd(doc.RootElement);
                bool force = doc.RootElement.TryGetProperty("force", out var f) && f.GetBoolean();
                bool includeOcr = doc.RootElement.TryGetProperty("includeOcr", out var o) && o.GetBoolean();
                var (map, elapsedMs, fromCache) = _appMap.LearnOrLoad(hwnd, force, _stage, includeOcr);
                await WriteJsonAsync(res, 200, new { ok = true, map.ProcessName, controlCount = map.Controls.Count, elapsedMs, fromCache, controls = map.Controls });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/appmap/list")
            {
                await WriteJsonAsync(res, 200, new { ok = true, apps = _appMap.ListLearnedApps() });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/quota")
            {
                await WriteJsonAsync(res, 200, new { ok = true, quota = AiQuotaMonitor.GetSnapshot(triggerBackgroundRefresh: true) });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/chat")
            {
                int limit = int.TryParse(req.QueryString["limit"], out int lim) ? lim : 40;
                long sinceId = long.TryParse(req.QueryString["sinceId"], out long sid) ? sid : 0;
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    activeWorkspace = CrewChatBus.ActiveWorkspace,
                    workspaces = CrewChatBus.ListWorkspaces(),
                    markdownBoard = CrewChatBus.MarkdownBoardPath,
                    gptBusy = CrewChatBus.IsGptBusy,
                    deepseekBusy = CrewChatBus.IsDeepSeekBusy,
                    messages = CrewChatBus.GetMessages(limit, sinceId)
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/chat")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, await ExecuteCrewChatJsonAsync(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/pipeline")
            {
                using var doc = await ReadJsonBodyAsync(req);
                var receipt = await _pipeline.ExecuteAsync(doc.RootElement);
                await WriteJsonAsync(res, receipt.Ok ? 200 : 400, receipt);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/verify/pdf")
            {
                using var doc = await ReadJsonBodyAsync(req);
                string pdfPath = doc.RootElement.TryGetProperty("filePath", out var fp) ? (fp.GetString() ?? "") : "";
                bool valid = WorkflowPipelineEngine.VerifyNonEmptyPdfFile(pdfPath, out string detail);
                await WriteJsonAsync(res, valid ? 200 : 400, new { ok = valid, detail });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/fast-act")
            {
                if (_stage.PanicLocked) { await WriteJsonAsync(res, 423, new { ok = false, message = "GhostStage is panic-locked." }); return; }
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteFastActJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "POST" && path == "/task")
            {
                using var doc = await ReadJsonBodyAsync(req);
                await WriteJsonAsync(res, 200, ExecuteTaskJson(doc.RootElement));
                return;
            }

            if (req.HttpMethod == "GET" && path == "/ai-clients")
            {
                await WriteJsonAsync(res, 200, new { ok = true, clients = AiClientScanner.Scan() });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/ai-clients/connect")
            {
                using var doc = await ReadJsonBodyAsync(req);
                string id = doc.RootElement.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                var r = AiClientScanner.ConnectClient(id);
                await WriteJsonAsync(res, r.ok ? 200 : 400, new { r.ok, r.message });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/capture")
            {
                string? hwndStr = req.QueryString["hwnd"];
                if (!long.TryParse(hwndStr, out long hwndVal))
                {
                    await WriteJsonAsync(res, 400, new { ok = false, message = "Missing or invalid hwnd query parameter." });
                    return;
                }

                var png = _stage.CaptureWindowPng(new IntPtr(hwndVal));
                if (png is null)
                {
                    await WriteJsonAsync(res, 404, new { ok = false, message = "Failed to capture window." });
                    return;
                }

                if (req.QueryString["format"] == "base64")
                {
                    await WriteJsonAsync(res, 200, new
                    {
                        ok = true,
                        hwnd = hwndVal,
                        mimeType = "image/png",
                        bytes = png.Length,
                        base64 = Convert.ToBase64String(png)
                    });
                }
                else
                {
                    res.StatusCode = 200;
                    res.ContentType = "image/png";
                    res.ContentLength64 = png.Length;
                    await res.OutputStream.WriteAsync(png);
                    res.Close();
                }
                return;
            }

            if (req.HttpMethod == "POST" && path == "/mcp")
            {
                await HandleMcpAsync(req, res);
                return;
            }

            await WriteJsonAsync(res, 404, new { ok = false, message = $"Unknown route: {req.HttpMethod} {path}" });
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message });
            }
            catch { /* ignore broken pipe */ }
        }
    }

    private BackgroundActionResult ExecuteBackgroundAction(JsonElement root)
    {
        IntPtr hwnd = ResolveTargetHwnd(root);
        string action = root.TryGetProperty("action", out var actEl) ? (actEl.GetString() ?? "click").ToLowerInvariant() : "click";
        string? nameContains = root.TryGetProperty("nameContains", out var nameEl) ? nameEl.GetString() : null;
        string? automationId = root.TryGetProperty("automationId", out var idEl) ? idEl.GetString() : null;

        if (action is "set_text" or "type" or "value")
        {
            string text = root.TryGetProperty("text", out var txtEl) ? txtEl.GetString() ?? string.Empty : string.Empty;
            return BackgroundInteractor.SetText(hwnd, text, nameContains, automationId);
        }

        int? relX = root.TryGetProperty("x", out var xEl) && xEl.TryGetInt32(out int xv) ? xv : null;
        int? relY = root.TryGetProperty("y", out var yEl) && yEl.TryGetInt32(out int yv) ? yv : null;
        return BackgroundInteractor.ClickElement(hwnd, nameContains, automationId, relX, relY);
    }

    private (int statusCode, object body) ExecuteComputerUseJson(JsonElement root, bool rejectBlackFrame = false)
    {
        IntPtr hwnd = ResolveTargetHwnd(root);
        string action = root.TryGetProperty("action", out var actEl) ? (actEl.GetString() ?? "screenshot").ToLowerInvariant() : "screenshot";
        bool returnShot = root.TryGetProperty("returnScreenshot", out var shotEl) && shotEl.GetBoolean();

        if (action == "screenshot")
        {
            var png = _stage.CaptureWindowPng(hwnd, rejectBlackFrame);
            if (png is null)
                return (404, new { ok = false, action, message = "No usable screenshot. List windows again before retrying." });
            return (200, new
            {
                ok = true,
                action,
                hwnd = hwnd.ToInt64(),
                mimeType = "image/png",
                screenshotBase64 = Convert.ToBase64String(png)
            });
        }

        int? x = root.TryGetProperty("x", out var xEl) && xEl.TryGetInt32(out int xv) ? xv : null;
        int? y = root.TryGetProperty("y", out var yEl) && yEl.TryGetInt32(out int yv) ? yv : null;
        int? endX = root.TryGetProperty("endX", out var exEl) && exEl.TryGetInt32(out int exv) ? exv : null;
        int? endY = root.TryGetProperty("endY", out var eyEl) && eyEl.TryGetInt32(out int eyv) ? eyv : null;
        int? steps = root.TryGetProperty("steps", out var stEl) && stEl.TryGetInt32(out int stv) ? stv : null;
        int? durationMs = root.TryGetProperty("durationMs", out var dmEl) && dmEl.TryGetInt32(out int dmv) ? dmv : null;
        string? button = root.TryGetProperty("button", out var bEl) ? bEl.GetString() : "left";
        string? text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() : null;
        int? scrollX = root.TryGetProperty("scroll_x", out var sxEl) && sxEl.TryGetInt32(out int sxv) ? sxv : null;
        int? scrollY = root.TryGetProperty("scroll_y", out var syEl) && syEl.TryGetInt32(out int syv) ? syv : null;

        string[]? keys = null;
        if (root.TryGetProperty("keys", out var kEl) && kEl.ValueKind == JsonValueKind.Array)
        {
            keys = kEl.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => !string.IsNullOrEmpty(s)).ToArray();
        }

        var res = _computerUse.Execute(new ComputerUseRequest(hwnd, action, x, y, endX, endY, steps, durationMs, button, text, keys, scrollX, scrollY));
        string? shotB64 = null;
        if (returnShot && res.Ok)
        {
            Thread.Sleep(80);
            var png = _stage.CaptureWindowPng(hwnd, rejectBlackFrame);
            if (png is not null) shotB64 = Convert.ToBase64String(png);
        }

        return (res.Ok ? 200 : 400, new
        {
            ok = res.Ok,
            action = res.Action,
            channel = res.Channel,
            message = res.Message,
            matchedElement = res.MatchedElement,
            needsHumanTakeover = res.NeedsHumanTakeover,
            userIdleMs = Win32.GetUserIdleMilliseconds(),
            screenshotBase64 = shotB64
        });
    }

    private async Task<object> ExecuteBrowserJsonAsync(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? (a.GetString() ?? "list_tabs").ToLowerInvariant() : "list_tabs";
        int port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out int pv) ? pv : 9222;

        if (action == "launch")
        {
            string browser = root.TryGetProperty("browser", out var b) ? b.GetString() ?? "chrome" : "chrome";
            string? url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
            bool headless = root.TryGetProperty("headless", out var h) && h.GetBoolean();
            var r = await _browserCdp.LaunchDebugBrowserAsync(browser, port, url, headless);
            return new { r.ok, r.message, r.port };
        }

        if (action == "list_tabs")
        {
            var tabs = await _browserCdp.TryListTabsAsync(port);
            return tabs is null
                ? new { ok = false, message = $"No CDP browser on port {port}.", tabs = Array.Empty<CdpTabInfo>() }
                : new { ok = true, message = $"Found {tabs.Count} tabs.", tabs = tabs.ToArray() };
        }

        return await _browserCdp.ExecuteActionAsync(
            port,
            action,
            tabId: root.TryGetProperty("tabId", out var t) ? t.GetString() : null,
            url: root.TryGetProperty("url", out var u2) ? u2.GetString() : null,
            x: root.TryGetProperty("x", out var xEl) && xEl.TryGetInt32(out int xv) ? xv : null,
            y: root.TryGetProperty("y", out var yEl) && yEl.TryGetInt32(out int yv) ? yv : null,
            endX: root.TryGetProperty("endX", out var exEl) && exEl.TryGetInt32(out int exv) ? exv : null,
            endY: root.TryGetProperty("endY", out var eyEl) && eyEl.TryGetInt32(out int eyv) ? eyv : null,
            steps: root.TryGetProperty("steps", out var stEl) && stEl.TryGetInt32(out int stv) ? stv : null,
            text: root.TryGetProperty("text", out var tx) ? tx.GetString() : null,
            scrollY: root.TryGetProperty("scroll_y", out var syEl) && syEl.TryGetInt32(out int syv) ? syv : null,
            js: root.TryGetProperty("js", out var j) ? j.GetString() : null,
            button: root.TryGetProperty("button", out var bt) ? bt.GetString() ?? "left" : "left");
    }

    private static object ExecuteWpsExcelJson(JsonElement root) =>
        WpsComEngine.ExecuteSpreadsheet(
            action: root.TryGetProperty("action", out var a) ? a.GetString() ?? "read_cell" : "read_cell",
            filePath: root.TryGetProperty("filePath", out var f) ? f.GetString() ?? "" : "",
            sheetName: root.TryGetProperty("sheetName", out var s) ? s.GetString() : null,
            cell: root.TryGetProperty("cell", out var c) ? c.GetString() : null,
            value: root.TryGetProperty("value", out var v) ? v.GetString() : null,
            exportPdfPath: root.TryGetProperty("exportPdfPath", out var p) ? p.GetString() : null);

    private static object ExecuteWpsWordJson(JsonElement root) =>
        WpsComEngine.ExecuteWriter(
            action: root.TryGetProperty("action", out var a) ? a.GetString() ?? "read_text" : "read_text",
            filePath: root.TryGetProperty("filePath", out var f) ? f.GetString() ?? "" : "",
            text: root.TryGetProperty("text", out var t) ? t.GetString() : null,
            findText: root.TryGetProperty("findText", out var ft) ? ft.GetString() : null,
            replaceText: root.TryGetProperty("replaceText", out var rt) ? rt.GetString() : null,
            exportPdfPath: root.TryGetProperty("exportPdfPath", out var p) ? p.GetString() : null);

    private Task<object> StartReflexJsonAsync(JsonElement root)
    {
        if (_stage.PanicLocked)
            return Task.FromResult<object>(new { ok = false, message = "GhostStage is panic-locked. Clear panic lock first." });

        var cfg = new ReflexConfig(
            Mode: root.TryGetProperty("mode", out var m) ? m.GetString() ?? "fruit_ninja" : "fruit_ninja",
            Source: root.TryGetProperty("source", out var s) ? s.GetString() ?? "cdp" : "cdp",
            CdpPort: root.TryGetProperty("cdpPort", out var p) && p.TryGetInt32(out int pv) ? pv : 9222,
            TabId: root.TryGetProperty("tabId", out var t) ? t.GetString() : null,
            Hwnd: root.TryGetProperty("hwnd", out var h) && h.TryGetInt64(out long hv) ? hv : 0,
            IntervalMs: root.TryGetProperty("intervalMs", out var iv) && iv.TryGetInt32(out int ivv) ? ivv : 25,
            MinChroma: root.TryGetProperty("minChroma", out var mc) && mc.TryGetInt32(out int mcv) ? mcv : 65,
            AvoidDarkBombs: !root.TryGetProperty("avoidDarkBombs", out var ab) || ab.GetBoolean(),
            BombSafeRadius: root.TryGetProperty("bombSafeRadius", out var br) && br.TryGetInt32(out int brv) ? brv : 75,
            SliceRadius: root.TryGetProperty("sliceRadius", out var sr) && sr.TryGetInt32(out int srv) ? srv : 60,
            MaxDurationSeconds: root.TryGetProperty("maxDurationSeconds", out var md) && md.TryGetInt32(out int mdv) ? mdv : 60,
            TargetHexColor: root.TryGetProperty("targetHexColor", out var hc) ? hc.GetString() : null,
            ColorTolerance: root.TryGetProperty("colorTolerance", out var ct) && ct.TryGetInt32(out int ctv) ? ctv : 35,
            StopAfterFirstTrigger: !root.TryGetProperty("stopAfterFirstTrigger", out var sf) || sf.GetBoolean());
        ActivityLog.Record("Reflex", $"start:{cfg.Mode}", true, $"source={cfg.Source}, color={cfg.TargetHexColor ?? "-"}");
        return _reflex.StartAsync(cfg);
    }

    private object ExecuteFastActJson(JsonElement root)
    {
        IntPtr hwnd = ResolveTargetHwnd(root);
        string intent = root.TryGetProperty("intent", out var i) ? i.GetString() ?? "" : "";
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "click" : "click";
        string? text = root.TryGetProperty("text", out var t) ? t.GetString() : null;
        return _appMap.FastAct(hwnd, intent, action, text, _computerUse, _stage);
    }

    private static object ExecuteTaskJson(JsonElement root)
    {
        string act = root.TryGetProperty("action", out var a) ? (a.GetString() ?? "list").ToLowerInvariant() : "list";
        return act switch
        {
            "start" => new
            {
                ok = true,
                task = TaskProgressTracker.Start(
                    title: root.TryGetProperty("title", out var t) ? t.GetString() ?? "后台任务" : "后台任务",
                    totalSteps: root.TryGetProperty("totalSteps", out var ts) && ts.TryGetInt32(out int tsv) ? tsv : 100,
                    engine: root.TryGetProperty("engine", out var e) ? e.GetString() ?? "AI" : "AI",
                    taskId: root.TryGetProperty("taskId", out var id) ? id.GetString() : null)
            },
            "update" => new
            {
                ok = true,
                task = TaskProgressTracker.Update(
                    taskId: root.TryGetProperty("taskId", out var id) ? id.GetString() ?? "" : "",
                    currentStep: root.TryGetProperty("currentStep", out var cs) && cs.TryGetInt32(out int csv) ? csv : null,
                    percent: root.TryGetProperty("percent", out var pc) && pc.TryGetInt32(out int pcv) ? pcv : null,
                    statusText: root.TryGetProperty("statusText", out var st) ? st.GetString() : null)
            },
            "finish" => new
            {
                ok = true,
                task = TaskProgressTracker.Finish(
                    taskId: root.TryGetProperty("taskId", out var id) ? id.GetString() ?? "" : "",
                    ok: !root.TryGetProperty("ok", out var okEl) || okEl.GetBoolean(),
                    summary: root.TryGetProperty("summary", out var sm) ? sm.GetString() : null)
            },
            _ => new { ok = true, tasks = TaskProgressTracker.ListActive() }
        };
    }

    private static object ExecuteKeilJson(JsonElement root) =>
        EmbeddedEngine.ExecuteKeil(
            action: root.TryGetProperty("action", out var a) ? a.GetString() ?? "status" : "status",
            projectPath: root.TryGetProperty("projectPath", out var p) ? p.GetString() : null,
            rebuild: root.TryGetProperty("rebuild", out var r) && r.GetBoolean());

    private object ExecuteProteusJson(JsonElement root) =>
        EmbeddedEngine.ExecuteProteus(
            _stage,
            action: root.TryGetProperty("action", out var a) ? a.GetString() ?? "status" : "status",
            hwndOverride: root.TryGetProperty("hwnd", out var h) && h.TryGetInt64(out long hv) ? hv : 0);

    private async Task<object> ExecuteSmartDispatchAsync(JsonElement root)
    {
        string target = root.TryGetProperty("target", out var t) ? (t.GetString() ?? string.Empty).Trim() : string.Empty;
        string lower = target.ToLowerInvariant();
        string routedEngine;
        object result;
        string action = root.TryGetProperty("action", out var requestedAction) ? requestedAction.GetString()?.ToLowerInvariant() ?? "" : "";
        bool visual = root.TryGetProperty("allowVisual", out var allow) && allow.ValueKind == JsonValueKind.True;
        bool success = true;

        if ((action is "run" or "run_and_save" or "replay") && !root.TryGetProperty("hwnd", out _) &&
            target.Length > 0 && lower != "file_automation")
        {
            var candidates = _stage.ListStagedWindows().Where(window =>
                window.ProcessName.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                window.Title.Equals(target, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates.Length != 1)
                return new { ok = false, reason = "target_not_unique",
                    message = "No unique staged application matched. Pass an explicit HWND or a unique staged application name." };
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(root)!;
            arguments["hwnd"] = JsonSerializer.SerializeToElement(candidates[0].Hwnd.ToInt64());
            root = JsonSerializer.SerializeToElement(arguments);
        }

        if (!visual && (action is "screenshot" or "click" or "drag" or "move" or "type" or "scroll" or "keypress" or "double_click" or "hold_key"))
            return new { ok = false, reason = "visual_or_coordinate_action_required", message = "Use API calls or a verified ui_workflow. Visual dispatch requires allowVisual=true." };
        if (lower == "native_recipe")
        {
            routedEngine = "native_recipe";
            (success, result) = await NativeRecipe.RunAsync(root, _cts.Token);
        }
        else if (lower is "blender" or "blender_workflow")
        {
            routedEngine = "blender_workflow";
            (success, result) = await BlenderWorkflow.RunAsync(root, _cts.Token);
        }
        else if (action is "zip_files" or "resize_image" or "video_to_mp4" || lower == "file_automation")
        {
            routedEngine = "file_automation";
            (success, result) = await FileAutomation.ExecuteAsync(root, _cts.Token);
        }
        else if ((action is "run" or "run_and_save" or "replay") && root.TryGetProperty("hwnd", out _))
        {
            routedEngine = "ui_workflow";
            (success, result) = await SemanticWorkflow.RunAsync(_stage, root, _cts.Token);
        }
        else if (lower.StartsWith("http://") || lower.StartsWith("https://") || lower is "chrome" or "edge" or "browser" or "browser_cdp")
        {
            routedEngine = "browser_cdp";
            result = await ExecuteBrowserJsonAsync(root);
        }
        else if (lower.EndsWith(".xlsx") || lower.EndsWith(".xls") || lower.EndsWith(".et") || lower == "wps_excel")
        {
            routedEngine = "wps_excel";
            result = ExecuteWpsExcelJson(root);
        }
        else if (lower.EndsWith(".docx") || lower.EndsWith(".doc") || lower.EndsWith(".wps") || lower == "wps_word")
        {
            routedEngine = "wps_word";
            result = ExecuteWpsWordJson(root);
        }
        else if (lower.EndsWith(".uvproj") || lower.EndsWith(".uvprojx") || lower == "keil")
        {
            routedEngine = "keil_build";
            result = ExecuteKeilJson(root);
        }
        else if (lower.Contains("proteus") || lower == "pds")
        {
            routedEngine = "proteus_control";
            if (action == "run_rc_workflow")
                (success, result) = await ProteusReplay.RunAsync(_stage,
                    root.TryGetProperty("rebuild", out var rebuild) && rebuild.ValueKind == JsonValueKind.True, _cts.Token);
            else result = ExecuteProteusJson(root);
        }
        else if (lower.Contains("solidworks") || lower == "sw")
        {
            routedEngine = "solidworks";
            result = ExecuteSolidWorksJson(root);
        }
        else if (visual)
        {
            routedEngine = "computer_use";
            result = ExecuteComputerUseJson(root).body;
        }
        else if (root.TryGetProperty("hwnd", out var hwnd) && hwnd.TryGetInt64(out long window))
        {
            routedEngine = "inspect_window_uia";
            var nodes = BackgroundInteractor.InspectTree(new IntPtr(window));
            success = nodes.Any(node => node.Patterns.Length > 0);
            result = new { ok = success, nodes, message = success ? "Use these selectors in ui_workflow." : "No supported controls were exposed." };
        }
        else
        {
            return new { ok = false, reason = "no_code_route", message = "Discover the app and pass its HWND for control inspection, or select an application API." };
        }

        var routedResult = JsonSerializer.SerializeToElement(result, JsonOpts);
        if (routedResult.ValueKind == JsonValueKind.Object && routedResult.TryGetProperty("ok", out var routedOk)
            && routedOk.ValueKind == JsonValueKind.False)
            success = false;
        ActivityLog.Record("SmartRoute", routedEngine, success, $"target='{target}'");
        return new { ok = success, routedEngine, result };
    }

    private static async Task<object> ExecuteCrewChatJsonAsync(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? (a.GetString() ?? "read").Trim().ToLowerInvariant() : "read";
        string sender = root.TryGetProperty("sender", out var s) ? (s.GetString() ?? "User") : "User";
        string text = root.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
        string taskId = root.TryGetProperty("taskId", out var id) ? (id.GetString() ?? string.Empty) : string.Empty;
        int limit = root.TryGetProperty("limit", out var l) && l.TryGetInt32(out int lv) ? lv : 40;
        long sinceId = root.TryGetProperty("sinceId", out var si) && si.TryGetInt64(out long siv) ? siv : 0;

        switch (action)
        {
            case "read":
            case "list":
                return new
                {
                    ok = true,
                    activeWorkspace = CrewChatBus.ActiveWorkspace,
                    workspaces = CrewChatBus.ListWorkspaces(),
                    markdownBoard = CrewChatBus.MarkdownBoardPath,
                    gptBusy = CrewChatBus.IsGptBusy,
                    deepseekBusy = CrewChatBus.IsDeepSeekBusy,
                    messages = CrewChatBus.GetMessages(limit, sinceId)
                };
            case "set_workspace":
            {
                string ws = root.TryGetProperty("workspace", out var w) ? (w.GetString() ?? string.Empty) : text;
                CrewChatBus.SetWorkspace(ws);
                return new { ok = true, activeWorkspace = CrewChatBus.ActiveWorkspace };
            }
            case "post":
            case "send":
            {
                var msg = CrewChatBus.Post(sender, text);
                return new { ok = true, message = msg, markdownBoard = CrewChatBus.MarkdownBoardPath };
            }
            case "clear":
                CrewChatBus.Clear();
                return new { ok = true, message = "Crew chat cleared." };
            case "summon_gpt":
            case "gpt":
            {
                var r = await CrewChatBus.SummonGptAsync(text);
                return new { r.ok, r.message, reply = r.reply, markdownBoard = CrewChatBus.MarkdownBoardPath };
            }
            case "summon_deepseek":
            case "deepseek":
            {
                var r = await CrewChatBus.SummonDeepSeekAsync(text);
                return new { r.ok, r.message, reply = r.reply, markdownBoard = CrewChatBus.MarkdownBoardPath };
            }
            case "assignment_progress":
                return new { ok = CrewChatBus.ReportAssignmentProgress(taskId, text) };
            case "assignment_report":
            {
                var r = await CrewChatBus.DraftAssignmentReportAsync(taskId, text);
                return new { r.ok, r.message, reply = r.reply };
            }
            case "roundtable":
            case "debate":
                return await CrewChatBus.RunRoundtableAsync(text);
            default:
                return new { ok = false, message = $"Unknown crew_chat action '{action}'. Supported: read, post, clear, summon_gpt, summon_deepseek, roundtable, assignment_progress, assignment_report." };
        }
    }

    private static object ExecuteSolidWorksJson(JsonElement root) =>
        SolidWorksComEngine.ExecuteSolidWorks(
            action: root.TryGetProperty("action", out var a) ? a.GetString() ?? "status" : "status",
            propName: root.TryGetProperty("propName", out var pn) ? pn.GetString() : null,
            propValue: root.TryGetProperty("propValue", out var pv) ? pv.GetString() : null,
            dimensionName: root.TryGetProperty("dimensionName", out var dn) ? dn.GetString() : null,
            dimensionMeters: root.TryGetProperty("dimensionMeters", out var dm) && dm.TryGetDouble(out double dmv) ? dmv : null,
            exportPath: root.TryGetProperty("exportPath", out var ep) ? ep.GetString() : null);

    private async Task HandleMcpAsync(HttpListenerRequest req, HttpListenerResponse res)
    {
        using var doc = await ReadJsonBodyAsync(req);
        var root = doc.RootElement;
        JsonElement? id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : null;
        string method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? string.Empty : string.Empty;

        object? result = method switch
        {
            "initialize" => new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { tools = new { } },
                serverInfo = new { name = "ghoststage", version = "3.3.0" }
            },
            "tools/list" => new
            {
                tools = new object[]
                {
                    new
                    {
                        name = "list_windows",
                        description = "List visible Windows desktop windows and whether they are staged in GhostStage.",
                        inputSchema = new { type = "object", properties = new { } }
                    },
                    new
                    {
                        name = "discover_apps",
                        description = "Discover installed, Start menu and open applications without launching them. Returns suggested automation tools.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { filter = new { type = "string" }, scanPortable = new { type = "boolean" }, probeOpenWindows = new { type = "boolean" },
                                resolveLaunchers = new { type = "boolean", description = "Resolve app-package manifests, Start shortcuts, and MSI component paths without launching apps." } }
                        }
                    },
                    new
                    {
                        name = "prepare_window",
                        description = "Assess an unfamiliar Windows window without sending input. Reuse or create its local control profile and return candidate native operations and coverage gaps.",
                        inputSchema = new
                        {
                            type = "object", required = new[] { "hwnd" },
                            properties = new { hwnd = new { type = "integer" }, refresh = new { type = "boolean" } }
                        }
                    },
                    new
                    {
                        name = "scan_window_controls",
                        description = "Read the target window's UI Automation controls, window-relative bounds, and native menus. Optionally save stable selectors in a local profile. No input, activation, screenshot, or control values.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd" },
                            properties = new { hwnd = new { type = "integer" }, maxDepth = new { type = "integer" }, maxNodes = new { type = "integer" },
                                saveProfile = new { type = "string" } }
                        }
                    },
                    new
                    {
                        name = "query_window_control_profile",
                        description = "Look up recorded controls and coordinates without re-scanning or interacting with any window. Profile control IDs are usable with ui_workflow on a matching staged target.",
                        inputSchema = new
                        {
                            type = "object", required = new[] { "profile" },
                            properties = new { profile = new { type = "string" }, query = new { type = "string" },
                                controlId = new { type = "integer" }, offset = new { type = "integer" }, limit = new { type = "integer" } }
                        }
                    },
                    new
                    {
                        name = "scan_app_resources",
                        description = "Read compiled Win32 menu and dialog resources from an executable or resource module without launching it.",
                        inputSchema = new { type = "object", required = new[] { "path" }, properties = new { path = new { type = "string" } } }
                    },
                    new
                    {
                        name = "native_recipe",
                        description = "Run and verify a bundled app command-line workflow in a new disposable output folder. No UI or arbitrary command input.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "recipe", "executable", "outputRoot" },
                            properties = new { recipe = new { type = "string", @enum = NativeRecipe.Recipes },
                                executable = new { type = "string" }, outputRoot = new { type = "string" } }
                        }
                    },
                    new
                    {
                        name = "multisim_workflow",
                        description = "Verify and replay a 5 V divider in isolated NI Multisim 14.3. The project modes build an editable .ms14, save and reopen it in Multisim, verify its connection report and simulate the reopened design's topology.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "name", "outputRoot" },
                            properties = new { action = new { type = "string", @enum = new[] { "run_and_save", "replay", "run_project_and_save", "replay_project" } },
                                name = new { type = "string" }, outputRoot = new { type = "string" } }
                        }
                    },
                    new
                    {
                        name = "office_document_workflow",
                        description = "Create a sample Excel workbook, Word document, or PowerPoint presentation; close and reopen it in the original Office app to verify its contents; save and replay the verified workflow. Runs without a visible document window.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "name", "output" },
                            properties = new { action = new { type = "string", @enum = new[] { "run_and_save", "replay" } },
                                name = new { type = "string" }, output = new { type = "string" },
                                app = new { type = "string", @enum = new[] { "excel", "word", "powerpoint" },
                                    description = "Required for run_and_save. Replay uses the app stored with the workflow." } }
                        }
                    },
                    new
                    {
                        name = "blender_workflow",
                        description = "Create a new Blender scene and reopen it to verify animation, mesh, and material using Blender's background Python API.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "executable", "output" },
                            properties = new { action = new { type = "string", @enum = new[] { "verify_scene" } },
                                executable = new { type = "string" }, output = new { type = "string" } }
                        }
                    },
                    new
                    {
                        name = "ui_workflow",
                        description = "Run, save or replay verified UI Automation actions on a staged window. No screenshots or coordinate input.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "name", "hwnd" },
                            properties = new
                            {
                                action = new { type = "string", description = "run, run_and_save or replay" },
                                name = new { type = "string" },
                                hwnd = new { type = "integer" },
                                profile = new { type = "string", description = "Saved control profile when referencing target.controlId instead of an exact selector." },
                                steps = new
                                {
                                    type = "array",
                                    description = "Actions: set_value, invoke, toggle, select, expand, collapse, set_range, scroll, wait. Targets use automationId or exact name and controlType. expect uses target, property (present/value/selected/toggle/enabled/name/expanded/range/scroll_horizontal/scroll_vertical) and value."
                                }
                            }
                        }
                    },
                    new
                    {
                        name = "file_automation",
                        description = "Run verified local file operations with no app window or screenshots. Supports zip_files, resize_image, video_to_mp4 and replay. Outputs are never overwritten.",
                        inputSchema = new
                        {
                            type = "object", required = new[] { "action", "output" },
                            properties = new
                            {
                                action = new { type = "string" }, input = new { type = "string" },
                                inputs = new { type = "array", items = new { type = "string" } },
                                output = new { type = "string" }, width = new { type = "integer" },
                                saveAs = new { type = "string" }, name = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "stage_window",
                        description = "Move a window into GhostStage off-screen background stage with focus firewall protection.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                hwnd = new { type = "integer", description = "Target window handle (HWND)" },
                                titleContains = new { type = "string", description = "Substring match on window title" }
                            }
                        }
                    },
                    new
                    {
                        name = "inspect_window_uia",
                        description = "Silently inspect the Windows UI Automation control tree of a background/staged window without stealing focus.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd" },
                            properties = new { hwnd = new { type = "integer" } }
                        }
                    },
                    new
                    {
                        name = "act_window",
                        description = "Silently click or set text inside a background/staged window via UIA patterns or PostMessage without moving the physical mouse.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd", "action" },
                            properties = new
                            {
                                hwnd = new { type = "integer" },
                                action = new { type = "string", description = "click or set_text" },
                                nameContains = new { type = "string" },
                                automationId = new { type = "string" },
                                text = new { type = "string" },
                                x = new { type = "integer" },
                                y = new { type = "integer" }
                            }
                        }
                    },
                    new
                    {
                        name = "computer_use",
                        description = "Execute a zero-hijack Computer Use action (screenshot, click, double_click, drag, move, type, keypress, hold_key, scroll, wait) on a staged background window without moving the physical mouse.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd", "action" },
                            properties = new
                            {
                                hwnd = new { type = "integer" },
                                action = new { type = "string", description = "screenshot | click | double_click | drag | move | type | keypress | hold_key | scroll | wait" },
                                x = new { type = "integer" },
                                y = new { type = "integer" },
                                endX = new { type = "integer" },
                                endY = new { type = "integer" },
                                steps = new { type = "integer" },
                                durationMs = new { type = "integer" },
                                button = new { type = "string" },
                                text = new { type = "string" },
                                keys = new { type = "array", items = new { type = "string" } },
                                scroll_y = new { type = "integer" },
                                returnScreenshot = new { type = "boolean" }
                            }
                        }
                    },
                    new
                    {
                        name = "browser_cdp",
                        description = "100% zero-hijack Chrome/Edge web automation via native CDP (launch, list_tabs, navigate, click, drag, type, scroll, eval, screenshot).",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "launch | list_tabs | navigate | click | drag | type | scroll | eval | screenshot" },
                                port = new { type = "integer" },
                                browser = new { type = "string", description = "chrome | edge" },
                                headless = new { type = "boolean" },
                                tabId = new { type = "string" },
                                url = new { type = "string" },
                                x = new { type = "integer" },
                                y = new { type = "integer" },
                                endX = new { type = "integer" },
                                endY = new { type = "integer" },
                                text = new { type = "string" },
                                scroll_y = new { type = "integer" },
                                js = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "wps_excel",
                        description = "100% zero-hijack WPS Spreadsheets / Excel COM automation (read_cell, write_cell, create_and_write, list_sheets, export_pdf) with automatic FileTimeMachine backup.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "filePath" },
                            properties = new
                            {
                                action = new { type = "string" },
                                filePath = new { type = "string" },
                                sheetName = new { type = "string" },
                                cell = new { type = "string" },
                                value = new { type = "string" },
                                exportPdfPath = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "wps_word",
                        description = "100% zero-hijack WPS Writer / Word COM automation (read_text, append_text, create_and_write, replace_text, export_pdf) with automatic FileTimeMachine backup.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action", "filePath" },
                            properties = new
                            {
                                action = new { type = "string" },
                                filePath = new { type = "string" },
                                text = new { type = "string" },
                                findText = new { type = "string" },
                                replaceText = new { type = "string" },
                                exportPdfPath = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "solidworks",
                        description = "100% zero-hijack SolidWorks COM automation (status, get_property, set_property, set_dimension, rebuild, export) with automatic FileTimeMachine backup.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string" },
                                propName = new { type = "string" },
                                propValue = new { type = "string" },
                                dimensionName = new { type = "string" },
                                dimensionMeters = new { type = "number" },
                                exportPath = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "fast_act",
                        description = "ZERO-SCREENSHOT millisecond semantic action on ANY Windows app using GhostStage's self-learning AppMap cache. Specify hwnd (or titleContains) + natural-language intent (e.g. 'Pick Parts', 'Submit', '运行') without taking any screenshot.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "intent" },
                            properties = new
                            {
                                hwnd = new { type = "integer" },
                                titleContains = new { type = "string" },
                                intent = new { type = "string", description = "Button/control name or AutomationId to match" },
                                action = new { type = "string", description = "click | set_text" },
                                text = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "task_progress",
                        description = "Report real-time background task progress (start | update | finish | list) so the user sees a live progress bar in the GhostStage PiP overlay.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "start | update | finish | list" },
                                taskId = new { type = "string" },
                                title = new { type = "string" },
                                totalSteps = new { type = "integer" },
                                currentStep = new { type = "integer" },
                                percent = new { type = "integer" },
                                statusText = new { type = "string" },
                                summary = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "smart_dispatch",
                        description = "Route to an application API, verified file operation or UI Automation workflow. Unknown targets never fall back to images or coordinates unless allowVisual=true.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "target", "action" },
                            properties = new
                            {
                                target = new { type = "string" },
                                action = new { type = "string" },
                                filePath = new { type = "string" },
                                projectPath = new { type = "string" },
                                url = new { type = "string" },
                                hwnd = new { type = "integer" },
                                name = new { type = "string" },
                                steps = new { type = "array" },
                                input = new { type = "string" },
                                inputs = new { type = "array", items = new { type = "string" } },
                                output = new { type = "string" },
                                width = new { type = "integer" },
                                saveAs = new { type = "string" },
                                allowVisual = new { type = "boolean" }
                            }
                        }
                    },
                    new
                    {
                        name = "keil_build",
                        description = "Headless zero-popup Keil uVision5 CLI build (UV4.exe -b/-r) returning parsed error/warning counts and build log.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "status | build" },
                                projectPath = new { type = "string" },
                                rebuild = new { type = "boolean" }
                            }
                        }
                    },
                    new
                    {
                        name = "proteus_control",
                        description = "Silent Proteus 8 control. run_rc_workflow builds and verifies a 1 kHz / 2 kHz RC circuit on an isolated desktop. Other actions: status, new_project, open_project, save_project, save_project_as, start_sim, stop_sim, play, stop, pause, step, restart_sim, schematic, pick_parts, zoom_all.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string" },
                                hwnd = new { type = "integer" },
                                rebuild = new { type = "boolean", description = "For run_rc_workflow, rebuild the circuit from a blank project instead of reusing the verified schematic." }
                            }
                        }
                    },
                    new
                    {
                        name = "reflex_engine",
                        description = "System 1 millisecond local visual reflex loop (~2ms/frame, 0 cloud latency, 0 mouse hijack). Modes: fruit_ninja | click_motion | watch_color (targetHexColor).",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "start | stop | status" },
                                mode = new { type = "string", description = "fruit_ninja | click_motion | watch_color" },
                                source = new { type = "string", description = "cdp | window" },
                                cdpPort = new { type = "integer" },
                                hwnd = new { type = "integer" },
                                targetHexColor = new { type = "string", description = "Hex color e.g. #22C55E for watch_color mode" },
                                colorTolerance = new { type = "integer" },
                                stopAfterFirstTrigger = new { type = "boolean" },
                                intervalMs = new { type = "integer" },
                                avoidDarkBombs = new { type = "boolean" },
                                maxDurationSeconds = new { type = "integer" }
                            }
                        }
                    },
                    new
                    {
                        name = "file_time_machine",
                        description = "List or restore automatic FileTimeMachine backups created before AI modifies WPS/SolidWorks files.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "list | restore" },
                                backupId = new { type = "string" }
                            }
                        }
                    },
                    new
                    {
                        name = "capture_staged_window",
                        description = "Silently capture a PNG screenshot without stealing focus. With taskId and fileName, also save a Proteus waveform in the active assignment folder.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd" },
                            properties = new
                            {
                                hwnd = new { type = "integer" },
                                taskId = new { type = "string", description = "Active GPT assignment ID" },
                                fileName = new { type = "string", description = "波形_1kHz.png or 波形_2kHz.png" }
                            }
                        }
                    },
                    new
                    {
                        name = "recall_window",
                        description = "Bring a staged window back to the primary desktop (e.g. for human takeover / login / captcha).",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "hwnd" },
                            properties = new { hwnd = new { type = "integer" } }
                        }
                    },
                    new
                    {
                        name = "get_firewall_stats",
                        description = "Get GhostStage focus firewall stats and currently staged windows.",
                        inputSchema = new { type = "object", properties = new { } }
                    },
                    new
                    {
                        name = "crew_chat",
                        description = "Read/post messages in the GhostStage 3-AI Roundtable Group Chat (User + DeepSeek + GPT + Antigravity), or summon GPT/DeepSeek to reply directly without manual copy-pasting.",
                        inputSchema = new
                        {
                            type = "object",
                            required = new[] { "action" },
                            properties = new
                            {
                                action = new { type = "string", description = "read | post | clear | summon_gpt | summon_deepseek | roundtable | assignment_progress | assignment_report" },
                                sender = new { type = "string", description = "Sender name when action=post (e.g. Antigravity, GPT, DeepSeek, User)" },
                                text = new { type = "string", description = "Message, instruction, assignment progress, or measured evidence for DeepSeek" },
                                taskId = new { type = "string", description = "Active GPT assignment ID for assignment_progress or assignment_report" },
                                limit = new { type = "integer", description = "Max messages to return when action=read" },
                                sinceId = new { type = "integer", description = "Only return messages with id > sinceId" }
                            }
                        }
                    },
                    new
                    {
                        name = "run_pipeline",
                        description = "Run a verified zero-hijack cross-app workflow pipeline (either an arbitrary declarative 'steps' array or a built-in 'preset') with strict full read-back verification, 20ms foreground/cursor/clipboard zero-tolerance gate, and mid-run Panic Stop truncation.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                name = new { type = "string", description = "Optional name for custom steps pipeline" },
                                steps = new { type = "array", description = "Arbitrary declarative cross-app step array (browser_extract | wps_excel_write_verify | wps_word_write_verify | wps_export_pdf_verify | keil_build)" },
                                preset = new { type = "string", description = "Built-in preset: web_to_excel_pdf | web_to_word_pdf | keil_to_word_pdf" },
                                url = new { type = "string" },
                                projectPath = new { type = "string" },
                                outputDir = new { type = "string" },
                                cdpPort = new { type = "integer" },
                                headless = new { type = "boolean" }
                            }
                        }
                    }
                }
            },
            "tools/call" => await HandleMcpToolCallAsync(root.GetProperty("params"), req.Headers["X-GhostStage-Assignment"]),
            _ => null
        };

        if (result is null)
        {
            await WriteJsonAsync(res, 200, new
            {
                jsonrpc = "2.0",
                id,
                error = new { code = -32601, message = $"Method not found: {method}" }
            });
            return;
        }

        await WriteJsonAsync(res, 200, new { jsonrpc = "2.0", id, result });
    }

    private static bool IsTrustedLocalOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<object> HandleMcpToolCallAsync(JsonElement parameters, string? assignmentId)
    {
        string name = parameters.GetProperty("name").GetString() ?? string.Empty;
        var args = parameters.TryGetProperty("arguments", out var a) ? a : default;

        uint assignmentPid = assignmentId is null ? 0 : CrewChatBus.GetAssignmentProteusProcessId(assignmentId);
        if (assignmentPid != 0 && !_stage.PanicLocked &&
            name is "list_windows" or "capture_staged_window" or "computer_use" or "proteus_control")
        {
            await RefreshAssignmentProteusWindowAsync(assignmentPid);
            assignmentPid = CrewChatBus.GetAssignmentProteusProcessId(assignmentId!);
        }
        if (assignmentId is not null && assignmentPid != 0 && name == "proteus_control" &&
            args.ValueKind == JsonValueKind.Object && !args.TryGetProperty("hwnd", out _))
        {
            IntPtr main = CrewChatBus.FindProteusMainWindow(assignmentPid);
            if (main != IntPtr.Zero)
            {
                var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args)!;
                arguments["hwnd"] = JsonSerializer.SerializeToElement(main.ToInt64());
                args = JsonSerializer.SerializeToElement(arguments);
            }
        }
        if (assignmentId is not null && !AllowsAssignmentTool(assignmentId, assignmentPid, name, args))
        {
            ActivityLog.Record("Proteus", "assignment_scope", false,
                $"Task {assignmentId}, assigned PID {assignmentPid}, tool {name}, requested HWND {ResolveTargetHwnd(args).ToInt64()}.");
            return new { isError = true, content = new[] { new { type = "text",
                text = assignmentPid == 0 ? "Assignment is inactive." :
                    "Action is outside the assigned Proteus window scope. Re-list Proteus windows and pass the integer hwnd for the live main window or an owned dialog." } } };
        }

        // Unified Panic Stop gate for all state-mutating MCP tools
        bool isReadOnlyTool = name is "list_windows" or "inspect_window_uia" or "capture_staged_window"
            or "get_firewall_stats" or "recall_window" or "discover_apps" or "scan_window_controls" or "scan_app_resources"
            or "query_window_control_profile" or "prepare_window";
        if (_stage.PanicLocked && !isReadOnlyTool)
        {
            return new { isError = true, content = new[] { new { type = "text", text = "GhostStage is panic-locked. Unlock locally via Ctrl+Alt+Esc or the Tray Control Panel." } } };
        }

        switch (name)
        {
            case "discover_apps":
            {
                var inventory = await ApplicationInventory.DiscoverAsync(_stage, args, _cts.Token);
                return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(inventory, JsonOpts) } } };
            }
            case "prepare_window":
            {
                var hwnd = IntPtr.Zero;
                var refresh = false;
                if (args.ValueKind == JsonValueKind.Object)
                {
                    if (args.TryGetProperty("hwnd", out var handle) && handle.ValueKind == JsonValueKind.Number && handle.TryGetInt64(out var id)) hwnd = new IntPtr(id);
                    refresh = args.TryGetProperty("refresh", out var force) && force.ValueKind == JsonValueKind.True;
                }
                bool staged = _stage.ListStagedWindows().Any(window => window.Hwnd == hwnd);
                var (ok, result) = await WindowCompatibility.PrepareAsync(hwnd, refresh, staged, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "scan_window_controls":
            {
                var hwnd = IntPtr.Zero;
                int depth = 24;
                int nodes = 600;
                string? profile = null;
                if (args.ValueKind == JsonValueKind.Object)
                {
                    if (args.TryGetProperty("hwnd", out var handle) && handle.ValueKind == JsonValueKind.Number && handle.TryGetInt64(out long id)) hwnd = new IntPtr(id);
                    if (args.TryGetProperty("maxDepth", out var maxDepth) && maxDepth.ValueKind == JsonValueKind.Number && maxDepth.TryGetInt32(out int d)) depth = d;
                    if (args.TryGetProperty("maxNodes", out var maxNodes) && maxNodes.ValueKind == JsonValueKind.Number && maxNodes.TryGetInt32(out int n)) nodes = n;
                    if (args.TryGetProperty("saveProfile", out var save) && save.ValueKind == JsonValueKind.String) profile = save.GetString();
                }
                var (ok, result) = await WindowControlScan.ScanAsync(hwnd, depth, nodes, _cts.Token, profile);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "query_window_control_profile":
            {
                string? ReadString(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v)
                    && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                int? ReadInt(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v)
                    && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int value) ? value : null;
                try
                {
                    object result = ControlProfile.Query(ReadString("profile") ?? "", ReadString("query"), ReadInt("controlId"),
                        ReadInt("offset") ?? 0, ReadInt("limit") ?? 80);
                    return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
                {
                    return new { isError = true, content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { ok = false, message = ex.Message }, JsonOpts) } } };
                }
            }
            case "scan_app_resources":
            {
                string path = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : "";
                var (ok, result) = PeControlResources.Scan(path);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "native_recipe":
            {
                var (ok, result) = await NativeRecipe.RunAsync(args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "office_document_workflow":
            {
                var (ok, result) = await OfficeDocumentWorkflow.RunAsync(args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "multisim_workflow":
            {
                var (ok, result) = await MultisimWorkflow.RunAsync(_stage, args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "blender_workflow":
            {
                var (ok, result) = await BlenderWorkflow.RunAsync(args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "ui_workflow":
            {
                var (ok, result) = await SemanticWorkflow.RunAsync(_stage, args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "file_automation":
            {
                var (ok, result) = await FileAutomation.ExecuteAsync(args, _cts.Token);
                return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
            }
            case "run_pipeline":
            {
                var r = await _pipeline.ExecuteAsync(args);
                var json = JsonSerializer.Serialize(r, JsonOpts);
                return new { isError = !r.Ok, content = new[] { new { type = "text", text = json } } };
            }
            case "crew_chat":
            {
                var r = await ExecuteCrewChatJsonAsync(args);
                var json = JsonSerializer.Serialize(r, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "browser_cdp":
            {
                var r = await ExecuteBrowserJsonAsync(args);
                var json = JsonSerializer.Serialize(r, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "wps_excel":
            {
                var json = JsonSerializer.Serialize(ExecuteWpsExcelJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "wps_word":
            {
                var json = JsonSerializer.Serialize(ExecuteWpsWordJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "solidworks":
            {
                var json = JsonSerializer.Serialize(ExecuteSolidWorksJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "fast_act":
            {
                if (_stage.PanicLocked)
                    return new { isError = true, content = new[] { new { type = "text", text = "GhostStage is panic-locked." } } };
                var json = JsonSerializer.Serialize(ExecuteFastActJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "task_progress":
            {
                var json = JsonSerializer.Serialize(ExecuteTaskJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "smart_dispatch":
            {
                if (_stage.PanicLocked)
                    return new { isError = true, content = new[] { new { type = "text", text = "GhostStage is panic-locked." } } };
                var r = await ExecuteSmartDispatchAsync(args);
                return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(r, JsonOpts) } } };
            }
            case "keil_build":
            {
                if (_stage.PanicLocked)
                    return new { isError = true, content = new[] { new { type = "text", text = "GhostStage is panic-locked." } } };
                var json = JsonSerializer.Serialize(ExecuteKeilJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "proteus_control":
            {
                if (_stage.PanicLocked)
                    return new { isError = true, content = new[] { new { type = "text", text = "GhostStage is panic-locked." } } };
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var action)
                    && action.GetString() == "run_rc_workflow")
                {
                    if (assignmentId is not null)
                        return new { isError = true, content = new[] { new { type = "text", text = "This workflow creates its own isolated Proteus instance." } } };
                    bool rebuild = args.TryGetProperty("rebuild", out var force) && force.ValueKind == JsonValueKind.True;
                    var (ok, result) = await ProteusReplay.RunAsync(_stage, rebuild, _cts.Token);
                    return new { isError = !ok, content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, JsonOpts) } } };
                }
                var json = JsonSerializer.Serialize(ExecuteProteusJson(args), JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "reflex_engine":
            {
                string act = args.TryGetProperty("action", out var actEl) ? (actEl.GetString() ?? "status").ToLowerInvariant() : "status";
                object payload = act switch
                {
                    "start" => await StartReflexJsonAsync(args),
                    "stop" => _reflex.Stop(),
                    _ => _reflex.GetStatus()
                };
                var json = JsonSerializer.Serialize(payload, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "file_time_machine":
            {
                string act = args.TryGetProperty("action", out var actEl) ? (actEl.GetString() ?? "list").ToLowerInvariant() : "list";
                object payload = act == "restore"
                    ? FileTimeMachine.Restore(args.TryGetProperty("backupId", out var bEl) ? bEl.GetString() : null)
                    : new { ok = true, backups = FileTimeMachine.ListBackups() };
                var json = JsonSerializer.Serialize(payload, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "list_windows":
            {
                var windows = _stage.ListDesktopWindows();
                if (assignmentId is not null)
                    windows = windows.Where(w => w.ProcessId == assignmentPid
                        && w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase)).ToList();
                var json = JsonSerializer.Serialize(windows, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "stage_window":
            {
                var hwnd = ResolveTargetHwnd(args);
                var r = ((bool ok, string message, StagedWindow? window))_uiInvoke(() => _stage.StageWindow(hwnd))!;
                var json = JsonSerializer.Serialize(new { r.ok, r.message, hwnd = r.window?.Hwnd.ToInt64() ?? hwnd.ToInt64() }, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "inspect_window_uia":
            {
                var hwnd = ResolveTargetHwnd(args);
                var nodes = BackgroundInteractor.InspectTree(hwnd);
                var json = JsonSerializer.Serialize(new { ok = true, count = nodes.Count, nodes }, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "act_window":
            {
                var r = ExecuteBackgroundAction(args);
                var json = JsonSerializer.Serialize(r, JsonOpts);
                return new { isError = !r.Ok, content = new[] { new { type = "text", text = json } } };
            }
            case "computer_use":
            {
                var (statusCode, body) = ExecuteComputerUseJson(args, rejectBlackFrame: assignmentId is not null);
                var json = JsonSerializer.Serialize(body, JsonOpts);
                return new { isError = statusCode >= 400, content = new[] { new { type = "text", text = json } } };
            }
            case "recall_window":
            {
                var hwnd = ResolveTargetHwnd(args);
                var r = ((bool ok, string message))_uiInvoke(() => _stage.RecallWindow(hwnd, true))!;
                var json = JsonSerializer.Serialize(new { r.ok, r.message }, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            case "capture_staged_window":
            {
                var hwnd = ResolveTargetHwnd(args);
                bool save = args.TryGetProperty("fileName", out var fileName);
                if (save)
                {
                    if (_stage.PanicLocked || !IsStagedProteusProcess(hwnd))
                        return new { isError = true, content = new[] { new { type = "text", text = "Assignment capture requires a staged Proteus process." } } };
                }
                var png = _stage.CaptureWindowPng(hwnd, rejectBlackFrame: save || assignmentId is not null);
                if (png is null)
                    return new { isError = true, content = new[] { new { type = "text", text = "No usable screenshot. List windows again before retrying." } } };
                var content = new List<object>
                {
                    new { type = "image", data = Convert.ToBase64String(png), mimeType = "image/png" }
                };
                if (save)
                {
                    string taskId = args.TryGetProperty("taskId", out var id) ? id.GetString() ?? "" : "";
                    string? savedPath = CrewChatBus.SaveAssignmentWaveform(taskId, fileName.GetString() ?? "", png);
                    if (savedPath is null)
                        return new { isError = true, content = new[] { new { type = "text", text = "Unknown assignment or waveform name, or destination already exists." } } };
                    content.Add(new { type = "text", text = $"Saved: {savedPath}" });
                }
                return new { content };
            }
            case "get_firewall_stats":
            {
                var json = JsonSerializer.Serialize(new
                {
                    firewallEnabled = _stage.FirewallEnabled,
                    blockedFocusSteals = _stage.TotalBlockedFocusSteals,
                    preventedMinimizes = _stage.TotalPreventedMinimizes,
                    stagedCount = _stage.ListStagedWindows().Count
                }, JsonOpts);
                return new { content = new[] { new { type = "text", text = json } } };
            }
            default:
                return new { isError = true, content = new[] { new { type = "text", text = $"Unknown tool: {name}" } } };
        }
    }

    private async Task RefreshAssignmentProteusWindowAsync(uint pid)
    {
        IntPtr hwnd = CrewChatBus.FindProteusMainWindow(pid);
        if (hwnd == IntPtr.Zero ||
            (Win32.IsWindowVisible(hwnd) && _stage.ListStagedWindows().Any(w => w.Hwnd == hwnd))) return;

        bool restored = (bool)_uiInvoke(() => !_stage.PanicLocked && _stage.StageWindow(hwnd, showHidden: true).ok)!;
        if (!restored) return;
        ActivityLog.Record("Proteus", "recover_assignment_window", true, $"Restored the Proteus task window for PID {pid}.");
        await Task.Delay(280);
    }

    private bool AllowsAssignmentTool(string id, uint pid, string name, JsonElement args)
    {
        if (pid == 0 || _stage.PanicLocked) return false;
        if (name is "list_windows" or "get_firewall_stats") return true;
        if (args.ValueKind != JsonValueKind.Object) return false;
        if (name == "crew_chat")
            return args.TryGetProperty("taskId", out var taskId) && taskId.GetString() == id
                && args.TryGetProperty("action", out var action)
                && action.GetString() is "assignment_progress" or "assignment_report";
        if (name is not ("stage_window" or "inspect_window_uia" or "scan_window_controls" or "act_window" or "computer_use"
            or "capture_staged_window" or "proteus_control")) return false;
        if (!args.TryGetProperty("hwnd", out var target) || !target.TryGetInt64(out long hwnd)) return false;
        var window = new IntPtr(hwnd);
        Win32.GetWindowThreadProcessId(window, out uint windowPid);
        return windowPid == pid && (name == "stage_window" || IsStagedProteusProcess(window));
    }

    private bool IsStagedProteusProcess(IntPtr hwnd)
    {
        var (pid, name) = Win32.GetProcessInfo(hwnd);
        return name.Equals("PDS", StringComparison.OrdinalIgnoreCase)
            && _stage.ListStagedWindows().Any(w => w.ProcessId == pid && w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase));
    }

    private IntPtr ResolveTargetHwnd(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("hwnd", out var hwndEl) && hwndEl.TryGetInt64(out long val))
                return new IntPtr(val);

            if (root.TryGetProperty("titleContains", out var titleEl))
            {
                string? needle = titleEl.GetString();
                if (!string.IsNullOrWhiteSpace(needle))
                {
                    var match = _stage.ListDesktopWindows()
                        .FirstOrDefault(w => w.Title.Contains(needle, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        return new IntPtr(match.Hwnd);
                }
            }
        }
        return IntPtr.Zero;
    }

    private static async Task<JsonDocument> ReadJsonBodyAsync(HttpListenerRequest req)
    {
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        string body = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body)) body = "{}";
        return JsonDocument.Parse(body);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public void Dispose()
    {
        _reflex.Dispose();
        _browserCdp.Dispose();
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
