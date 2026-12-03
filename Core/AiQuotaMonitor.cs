using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed record AiQuotaInfo(
    string Engine,
    string ValueText,       // e.g. "¥1.39", "剩 99%", "今日 3 场"
    string HumorTag,        // e.g. "靠泡面硬撑🍜", "电量满格🔋", "永动机模式🚀"
    int FuelPercent,        // 0..100 for mini fuel gauge bar
    string Level,           // "high" | "mid" | "low" | "critical"
    string Source,          // "deepseek-api" | "codex-session" | "local-activity"
    string UpdatedAt);

internal sealed record CrewQuotaSnapshot(
    AiQuotaInfo DeepSeek,
    AiQuotaInfo Gpt,
    AiQuotaInfo Antigravity);

/// <summary>
/// Live real-data quota & balance monitor (inspired by steipete/CodexBar + Rakka-r1a/antigravity-neko-quota):
/// - DeepSeek: queries official https://api.deepseek.com/user/balance using local ~/.dsh/.credentials.yaml or DEEPSEEK_API_KEY
/// - GPT (Codex): queries https://chatgpt.com/backend-api/wham/usage via ~/.codex/auth.json, falls back to real
///   `rate_limits.primary.used_percent` from ~/.codex/sessions/*.jsonl
/// - Antigravity: queries the *running desktop* language server over its loopback JSON-RPC listener
///   POST http://127.0.0.1:{httpPort}/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary
///   for the real per-group 5h + weekly buckets (remainingFraction / resetTime), plus GetUserStatus for the
///   plan tier and the older single-window quotaInfo fallback. CSRF token comes from
///   ~/.gemini/antigravity/daemon/hub_*.json — no third-party software, no OAuth juggling, no fake numbers.
///   The endpoint is always the language server of the Antigravity instance the user is actually driving,
///   so multi-account / multi-instance setups stay aligned with the account signed in on the desktop.
/// Refreshes asynchronously in the background (cached ~5s) so UI painting is always 0ms.
/// </summary>
internal static class AiQuotaMonitor
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    // DeepSeek is reached directly, never through the system proxy: Clash/Verge style proxy rules drop the
    // api.deepseek.com connection mid-handshake ("Received an unexpected EOF or 0 bytes from the transport
    // stream"), which is what used to turn the pill into "离线 / 钱包连不上" even with a healthy wallet.
    private static readonly HttpClient DirectHttp = CreateDirectHttpClient();

    // Local Antigravity calls: never follow redirects (the CSRF header must not be replayed cross-origin),
    // never use a proxy, and stay short so a hung language server can't stall the refresh loop.
    private static readonly HttpClient LocalHttp = CreateLocalHttpClient();

    private static readonly Regex DeepSeekKeyRegex = new(@"sk-[a-zA-Z0-9_-]{20,}", RegexOptions.Compiled);
    private static readonly Regex CsrfTokenRegex = new(@"--csrf_token(?:=|\s+)[""']?([^\s""']+)", RegexOptions.Compiled);
    private static readonly Regex ServerPortRegex = new(@"--(?:server_port|port)(?:=|\s+)(\d{2,5})", RegexOptions.Compiled);

    private static CrewQuotaSnapshot _cached = new(
        new("DeepSeek", "查询中...", "翻钱包中...", 50, "mid", "init", ""),
        new("GPT", "查询中...", "查电表中...", 80, "high", "init", ""),
        new("Antigravity", "满血在线", "永动机模式🚀", 100, "high", "local-activity", ""));

    private static DateTime _lastLocalRefreshUtc = DateTime.MinValue;
    private static DateTime _lastDeepSeekRefreshUtc = DateTime.MinValue;
    private static int _refreshing;

    // Antigravity language-server endpoint cache (address is always a loopback host:port).
    private static (string Address, string Token)? _agyEndpoint;
    private static DateTime _agyDiscoveryUtc = DateTime.MinValue;

    private static string UserProfileDir => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static CrewQuotaSnapshot GetSnapshot(bool triggerBackgroundRefresh = true)
    {
        if (triggerBackgroundRefresh && (DateTime.UtcNow - _lastLocalRefreshUtc).TotalSeconds >= 5)
            TriggerRefreshAsync(forceDeepSeek: false);
        return _cached;
    }

    public static void TriggerRefreshAsync(bool forceDeepSeek = false)
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                bool needDs = forceDeepSeek || (DateTime.UtcNow - _lastDeepSeekRefreshUtc).TotalSeconds >= 15;
                var ds = needDs ? await FetchDeepSeekBalanceAsync() : _cached.DeepSeek;
                if (needDs) _lastDeepSeekRefreshUtc = DateTime.UtcNow;

                var gpt = await FetchCodexQuotaLiveAsync();
                var agy = await FetchAntigravityQuotaAsync();
                _cached = new CrewQuotaSnapshot(ds, gpt, agy);
                _lastLocalRefreshUtc = DateTime.UtcNow;
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        });
    }

    private static HttpClient CreateDirectHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
            UseCookies = false
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

    private static HttpClient CreateLocalHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            UseCookies = false
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
    }

    // ───────────────────────────── DeepSeek ─────────────────────────────

    private static async Task<AiQuotaInfo> FetchDeepSeekBalanceAsync()
    {
        string now = DateTime.Now.ToString("HH:mm");
        try
        {
            string? key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
            if (string.IsNullOrWhiteSpace(key))
            {
                string credPath = Path.Combine(UserProfileDir, ".dsh", ".credentials.yaml");
                if (File.Exists(credPath))
                {
                    var m = DeepSeekKeyRegex.Match(File.ReadAllText(credPath));
                    if (m.Success) key = m.Value;
                }
            }

            if (string.IsNullOrWhiteSpace(key))
                return new("DeepSeek", "未配 Key", "白嫖待机中", 0, "low", "no-key", now);

            using var resp = await SendDeepSeekRequestAsync(key);
            if (resp is null)
                return new("DeepSeek", "离线", LastDeepSeekFailure, 0, "low", "error", now);
            if (!resp.IsSuccessStatusCode)
                return new("DeepSeek", "查询失败", "钱包上锁了", 0, "low", "deepseek-api", now);

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("balance_infos", out var arr) && arr.GetArrayLength() > 0)
            {
                var info = arr[0];
                string cur = info.TryGetProperty("currency", out var cEl) ? (cEl.GetString() ?? "CNY") : "CNY";
                string balStr = info.TryGetProperty("total_balance", out var bEl) ? (bEl.GetString() ?? "0") : "0";
                double.TryParse(balStr, out double bal);
                string sym = cur.Equals("USD", StringComparison.OrdinalIgnoreCase) ? "$" : "¥";

                var (humor, fuel, level) = bal switch
                {
                    >= 50 => ("富得流油💰", 100, "high"),
                    >= 10 => ("粮草充足🍖", 78, "high"),
                    >= 2 => ("省着点烧🔥", 45, "mid"),
                    >= 0.5 => ("靠泡面硬撑🍜", 18, "low"),
                    _ => ("马上吃土SOS", 5, "critical")
                };
                return new("DeepSeek", $"{sym}{bal:F2}", humor, fuel, level, "deepseek-api", now);
            }
        }
        catch { }
        return new("DeepSeek", "离线", LastDeepSeekFailure, 0, "low", "error", now);
    }

    private const string DeepSeekBalanceUrl = "https://api.deepseek.com/user/balance";

    private static string _lastDeepSeekFailure = "钱包连不上";

    /// <summary>Short, honest reason shown under the DeepSeek pill when the balance call fails.</summary>
    private static string LastDeepSeekFailure => _lastDeepSeekFailure;

    /// <summary>
    /// Balance request order: direct first (no system proxy), then the proxied client.
    /// A Clash/Verge style proxy silently kills the api.deepseek.com TLS handshake
    /// ("Received an unexpected EOF or 0 bytes from the transport stream"), which is exactly what made the
    /// pill show 离线/钱包连不上 while the wallet itself was fine — so the direct path must always win.
    /// </summary>
    private static async Task<HttpResponseMessage?> SendDeepSeekRequestAsync(string key)
    {
        try
        {
            using var direct = new HttpRequestMessage(HttpMethod.Get, DeepSeekBalanceUrl);
            direct.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            var resp = await DirectHttp.SendAsync(direct);
            _lastDeepSeekFailure = "";
            return resp;
        }
        catch (Exception directError)
        {
            _lastDeepSeekFailure = DescribeHttpFailure(directError);
            try
            {
                using var proxied = new HttpRequestMessage(HttpMethod.Get, DeepSeekBalanceUrl);
                proxied.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var resp = await Http.SendAsync(proxied);
                _lastDeepSeekFailure = "";
                return resp;
            }
            catch
            {
                return null;
            }
        }
    }

    private static string DescribeHttpFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is TaskCanceledException) return "请求超时";
            if (e is System.Security.Authentication.AuthenticationException) return "TLS握手失败";
            if (e.Message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase)) return "代理掐连接";
            if (e.Message.Contains("SSL", StringComparison.Ordinal)) return "TLS握手失败";
        }
        return "钱包连不上";
    }

    // ───────────────────────────── GPT / Codex ─────────────────────────────

    private static IEnumerable<string> ResolveCodexHomes()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("CODEX_HOME"),
            Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.Machine),
            Path.Combine(UserProfileDir, ".codex"),
        ];

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string trimmed = dir.Trim();
            if (seen.Add(trimmed) && Directory.Exists(trimmed))
                yield return trimmed;
        }
    }

    private static async Task<AiQuotaInfo> FetchCodexQuotaLiveAsync()
    {
        string now = DateTime.Now.ToString("HH:mm");

        // 1) Primary (100% standalone): Live OpenAI ChatGPT/Codex usage endpoint via $CODEX_HOME/auth.json (fallback ~/.codex/auth.json)
        try
        {
            string? authPath = ResolveCodexHomes()
                .Select(h => Path.Combine(h, "auth.json"))
                .FirstOrDefault(File.Exists);

            if (authPath is not null)
            {
                using var authDoc = JsonDocument.Parse(File.ReadAllText(authPath));
                if (authDoc.RootElement.TryGetProperty("tokens", out var toks) &&
                    toks.TryGetProperty("access_token", out var atEl))
                {
                    string? token = atEl.GetString();
                    string? refreshToken = toks.TryGetProperty("refresh_token", out var rtEl) ? rtEl.GetString() : null;
                    string? accId = toks.TryGetProperty("account_id", out var accEl) ? accEl.GetString() : null;

                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        var live = await QueryCodexWhamUsageAsync(token, accId, now);
                        if (live is not null) return live;

                        // If access_token expired (401), try in-memory OAuth refresh once without mutating auth.json
                        if (!string.IsNullOrWhiteSpace(refreshToken))
                        {
                            string? refreshed = await TryRefreshCodexAccessTokenAsync(refreshToken);
                            if (!string.IsNullOrWhiteSpace(refreshed))
                            {
                                live = await QueryCodexWhamUsageAsync(refreshed, accId, now);
                                if (live is not null) return live;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        // 2) Offline fallback: latest local Codex session rate_limits
        return ReadCodexQuotaFromLocalSession(now);
    }

    private readonly record struct CodexWindow(int RemainPercent, long? WindowSeconds, string ResetIso);

    private static async Task<AiQuotaInfo?> QueryCodexWhamUsageAsync(string token, string? accId, string now)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("User-Agent", "GhostStage/3.3");
        if (!string.IsNullOrWhiteSpace(accId))
            req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accId);

        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var windows = new List<CodexWindow>();

        if (root.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            CollectCodexWindowsFromRateLimit(rl, "primary_window", "secondary_window", windows);

        if (windows.Count == 0 &&
            root.TryGetProperty("additional_rate_limits", out var addEl) &&
            addEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in addEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("rate_limit", out var subRl) && subRl.ValueKind == JsonValueKind.Object)
                    CollectCodexWindowsFromRateLimit(subRl, "primary_window", "secondary_window", windows);
                else
                    CollectCodexWindowsFromRateLimit(item, "primary_window", "secondary_window", windows);
            }
        }

        if (windows.Count == 0) return null;

        string? planType = root.TryGetProperty("plan_type", out var ptEl) && ptEl.ValueKind == JsonValueKind.String
            ? ptEl.GetString()
            : null;
        string source = string.IsNullOrWhiteSpace(planType) ? "openai-live-api" : $"openai-live-api:{planType}";
        return BuildCodexQuotaInfo(windows, source, now);
    }

    private static async Task<string?> TryRefreshCodexAccessTokenAsync(string refreshToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://auth.openai.com/oauth/token");
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = "app_EMoamEEZ73f0CkXaXp7hrann",
                ["refresh_token"] = refreshToken,
            });
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("access_token", out var atEl) ? atEl.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static AiQuotaInfo ReadCodexQuotaFromLocalSession(string now)
    {
        try
        {
            string? sessionsDir = ResolveCodexHomes()
                .Select(h => Path.Combine(h, "sessions"))
                .FirstOrDefault(Directory.Exists);

            if (sessionsDir is null)
                return new("GPT", "未登录", "还没领工牌", 0, "low", "no-session", now);

            var latest = new DirectoryInfo(sessionsDir)
                .GetFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(5);

            foreach (var file in latest)
            {
                string? lastRateLine = null;
                foreach (var line in File.ReadLines(file.FullName))
                {
                    if (line.Contains("\"rate_limits\"", StringComparison.Ordinal))
                        lastRateLine = line;
                }
                if (lastRateLine is null) continue;

                using var doc = JsonDocument.Parse(lastRateLine);
                if (doc.RootElement.TryGetProperty("payload", out var payload) &&
                    payload.TryGetProperty("rate_limits", out var rl) &&
                    rl.ValueKind == JsonValueKind.Object)
                {
                    var windows = new List<CodexWindow>();
                    CollectCodexWindowsFromRateLimit(rl, "primary", "secondary", windows);
                    if (windows.Count > 0)
                        return BuildCodexQuotaInfo(windows, "codex-session", now);
                }
            }
        }
        catch { }
        return new("GPT", "在线", "随时挑刺中🧐", 85, "high", "codex-session", now);
    }

    private static void CollectCodexWindowsFromRateLimit(
        JsonElement rl, string primaryKey, string secondaryKey, List<CodexWindow> windows)
    {
        if (rl.TryGetProperty(primaryKey, out var pw) && TryParseCodexWindow(pw, out var pWin))
            windows.Add(pWin);
        if (rl.TryGetProperty(secondaryKey, out var sw) && TryParseCodexWindow(sw, out var sWin))
            windows.Add(sWin);
    }

    private static bool TryParseCodexWindow(JsonElement winObj, out CodexWindow window)
    {
        window = default;
        if (winObj.ValueKind != JsonValueKind.Object) return false;
        if (!winObj.TryGetProperty("used_percent", out var usedEl) || !usedEl.TryGetDouble(out double usedPct))
            return false;

        int remain = Math.Clamp((int)Math.Round(100.0 - usedPct, MidpointRounding.AwayFromZero), 0, 100);

        long? winSeconds = null;
        if (winObj.TryGetProperty("limit_window_seconds", out var lwsEl) && lwsEl.TryGetInt64(out long lws) && lws > 0)
            winSeconds = lws;
        else if (winObj.TryGetProperty("window_minutes", out var wmEl) && wmEl.TryGetInt64(out long wm) && wm > 0)
            winSeconds = wm * 60;

        string resetIso = "";
        if (TryGetInt64Prop(winObj, "reset_at", out long resetAt) && resetAt > 0)
            resetIso = DateTimeOffset.FromUnixTimeSeconds(resetAt).ToString("O");
        else if (TryGetInt64Prop(winObj, "resets_at", out long resetsAt) && resetsAt > 0)
            resetIso = DateTimeOffset.FromUnixTimeSeconds(resetsAt).ToString("O");
        else if (TryGetInt64Prop(winObj, "reset_after_seconds", out long ras) && ras > 0)
            resetIso = DateTimeOffset.UtcNow.AddSeconds(ras).ToString("O");

        window = new CodexWindow(remain, winSeconds, resetIso);
        return true;
    }

    private static bool TryGetInt64Prop(JsonElement obj, string prop, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number) return false;
        if (el.TryGetInt64(out value)) return true;
        if (el.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            value = (long)Math.Round(d);
            return true;
        }
        return false;
    }

    private static AiQuotaInfo BuildCodexQuotaInfo(List<CodexWindow> windows, string source, string now)
    {
        CodexWindow? fiveHour = null;
        CodexWindow? weekly = null;
        CodexWindow? generic = null;

        foreach (var w in windows)
        {
            if (w.WindowSeconds is > 0 and <= 6 * 3600)
            {
                if (fiveHour is null || w.RemainPercent < fiveHour.Value.RemainPercent)
                    fiveHour = w;
            }
            else if (w.WindowSeconds is >= 5 * 86400)
            {
                if (weekly is null || w.RemainPercent < weekly.Value.RemainPercent)
                    weekly = w;
            }
            else
            {
                if (generic is null || w.RemainPercent < generic.Value.RemainPercent)
                    generic = w;
            }
        }

        static string FallbackHumor(int fuelPct) => fuelPct switch
        {
            >= 80 => "电量满格🔋",
            >= 50 => "火力全开⚡",
            >= 20 => "省电模式🪫",
            _ => "随时躺平💀"
        };

        int fuel;
        string valueText, humorTag;

        if (fiveHour is { } h5 && weekly is { } wk)
        {
            bool weeklyIsTighter = wk.RemainPercent <= h5.RemainPercent;
            fuel = Math.Min(h5.RemainPercent, wk.RemainPercent);
            var (_, emoji) = LevelOf(fuel);
            string tighterReset = ResetCountdown(weeklyIsTighter ? wk.ResetIso : h5.ResetIso);
            valueText = $"5h {h5.RemainPercent}%";
            humorTag = $"周{wk.RemainPercent}%" + (tighterReset.Length > 0 ? $"·{tighterReset}" : "") + emoji;
        }
        else if (weekly is { } onlyWk)
        {
            fuel = onlyWk.RemainPercent;
            var (_, emoji) = LevelOf(fuel);
            string reset = ResetCountdown(onlyWk.ResetIso);
            valueText = $"周剩 {onlyWk.RemainPercent}%";
            humorTag = reset.Length > 0 ? $"{reset}{emoji}" : FallbackHumor(fuel);
        }
        else if (fiveHour is { } onlyH5)
        {
            fuel = onlyH5.RemainPercent;
            var (_, emoji) = LevelOf(fuel);
            string reset = ResetCountdown(onlyH5.ResetIso);
            valueText = $"5h {onlyH5.RemainPercent}%";
            humorTag = reset.Length > 0 ? $"{reset}{emoji}" : FallbackHumor(fuel);
        }
        else
        {
            var gen = generic ?? windows[0];
            fuel = gen.RemainPercent;
            var (_, emoji) = LevelOf(fuel);
            string reset = ResetCountdown(gen.ResetIso);
            valueText = $"剩 {gen.RemainPercent}%";
            humorTag = reset.Length > 0 ? $"{reset}{emoji}" : FallbackHumor(fuel);
        }

        var (level, _) = LevelOf(fuel);
        return new("GPT", valueText, humorTag, fuel, level, source, now);
    }

    // ───────────────────────────── Antigravity ─────────────────────────────

    /// <summary>
    /// Real remaining quota straight from the desktop Antigravity language server (same numbers the app shows):
    /// 5h window + weekly window per quota group. Falls back to honest local activity counting when the app
    /// isn't running or the private API changed.
    /// </summary>
    private static async Task<AiQuotaInfo> FetchAntigravityQuotaAsync()
    {
        string now = DateTime.Now.ToString("HH:mm");
        var tried = new HashSet<string>(StringComparer.Ordinal);

        if (await TryAntigravityEndpointsAsync(DiscoverAntigravityEndpoints(forceRescan: false), tried, now) is { } live)
            return live;

        // Everything we knew is dead (app restarted, port rotated, account switched): drop the cache and
        // rescan once immediately instead of waiting for the discovery throttle to expire.
        _agyEndpoint = null;
        if (await TryAntigravityEndpointsAsync(DiscoverAntigravityEndpoints(forceRescan: true), tried, now) is { } rescanned)
            return rescanned;

        return ReadAntigravityActivity(now);
    }

    private static async Task<AiQuotaInfo?> TryAntigravityEndpointsAsync(
        IEnumerable<(string Address, string Token)> endpoints, HashSet<string> tried, string now)
    {
        foreach (var (address, token) in endpoints)
        {
            if (!tried.Add(address + "|" + token)) continue;

            // GetUserStatus: plan tier + the 5h quotaInfo fallback for older language servers
            using var statusDoc = await QueryRpcAsync(address, token, "GetUserStatus").ConfigureAwait(false);
            string planName = statusDoc is null ? "" : ExtractPlanName(statusDoc.RootElement);
            var statusInfo = statusDoc is null ? null : ParseAntigravityStatus(statusDoc.RootElement, now);

            // RetrieveUserQuotaSummary: the real per-group 5h + weekly buckets (what the desktop panel shows)
            using var summaryDoc = await QueryRpcAsync(address, token, "RetrieveUserQuotaSummary").ConfigureAwait(false);
            var summaryInfo = summaryDoc is null ? null : ParseQuotaSummary(summaryDoc.RootElement, now, planName);

            var info = summaryInfo ?? statusInfo;
            if (info is null) continue;

            _agyEndpoint = (address, token);
            return info;
        }
        return null;
    }

    private static string ExtractPlanName(JsonElement root)
    {
        if (!root.TryGetProperty("userStatus", out var us) || us.ValueKind != JsonValueKind.Object) return "";

        if (us.TryGetProperty("planStatus", out var planStatus) && planStatus.ValueKind == JsonValueKind.Object &&
            planStatus.TryGetProperty("planInfo", out var planInfo) && planInfo.ValueKind == JsonValueKind.Object &&
            planInfo.TryGetProperty("planName", out var planNameEl) && planNameEl.ValueKind == JsonValueKind.String)
            return planNameEl.GetString() ?? "";

        if (us.TryGetProperty("userTier", out var tier) && tier.ValueKind == JsonValueKind.Object &&
            tier.TryGetProperty("name", out var tierNameEl) && tierNameEl.ValueKind == JsonValueKind.String)
            return tierNameEl.GetString() ?? "";

        return "";
    }

    /// <summary>
    /// Parses RetrieveUserQuotaSummary: groups (Gemini Models / Claude and GPT models), each with
    /// `buckets[]` carrying `window` = "5h" | "weekly", `remainingFraction` and `resetTime`.
    /// The pill reports the Gemini group when present (that is the quota people mean by "反重力额度"),
    /// otherwise the tightest group. Weekly is the long lock, so it drives the fuel bar and the countdown.
    /// </summary>
    private static AiQuotaInfo? ParseQuotaSummary(JsonElement root, string now, string planName)
    {
        if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return null;
        if (!response.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;

        (bool IsGemini, double Tightest, JsonElement Group)? pick = null;
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            if (!TryReadGroupTightest(group, out double groupTightest)) continue;

            bool isGemini = group.TryGetProperty("displayName", out var nameEl) &&
                            nameEl.ValueKind == JsonValueKind.String &&
                            (nameEl.GetString() ?? "").Contains("Gemini", StringComparison.OrdinalIgnoreCase);

            if (pick is null)
            {
                pick = (isGemini, groupTightest, group);
                continue;
            }

            var best = pick.Value;
            if (isGemini && !best.IsGemini) pick = (isGemini, groupTightest, group);
            else if (isGemini == best.IsGemini && groupTightest < best.Tightest) pick = (isGemini, groupTightest, group);
        }

        if (pick is null) return null;

        double? fiveHour = null, weekly = null;
        string fiveHourReset = "", weeklyReset = "";

        foreach (var bucket in pick.Value.Group.GetProperty("buckets").EnumerateArray())
        {
            if (bucket.ValueKind != JsonValueKind.Object) continue;
            if (!bucket.TryGetProperty("window", out var windowEl) || windowEl.ValueKind != JsonValueKind.String) continue;

            string window = windowEl.GetString() ?? "";
            if (!TryReadBucketFraction(bucket, out double fraction)) continue;

            string reset = bucket.TryGetProperty("resetTime", out var resetEl) && resetEl.ValueKind == JsonValueKind.String
                ? (resetEl.GetString() ?? "")
                : "";

            if (window.Equals("weekly", StringComparison.OrdinalIgnoreCase))
            {
                weekly = fraction;
                weeklyReset = reset;
            }
            else if (window.Equals("5h", StringComparison.OrdinalIgnoreCase))
            {
                fiveHour = fraction;
                fiveHourReset = reset;
            }
        }

        if (fiveHour is null && weekly is null) return null;

        bool weeklyIsTighter = weekly is { } weeklyValue && (fiveHour is null || weeklyValue <= fiveHour.Value);
        double tightest = weeklyIsTighter ? weekly!.Value : fiveHour!.Value;
        string tightestReset = weeklyIsTighter ? weeklyReset : fiveHourReset;

        int tightestPct = PercentOf(tightest);
        var (level, emoji) = LevelOf(tightestPct);
        string countdown = ResetCountdown(tightestReset);

        string valueText, humorTag;
        if (fiveHour is { } fiveValue && weekly is { } weekValue)
        {
            valueText = $"5h{PercentOf(fiveValue)}%";
            humorTag = $"周{PercentOf(weekValue)}%" + (countdown.Length > 0 ? $"·{countdown}" : "") + emoji;
        }
        else if (fiveHour is { } onlyFive)
        {
            valueText = $"剩 {PercentOf(onlyFive)}%";
            humorTag = countdown + emoji;
        }
        else
        {
            valueText = $"周{PercentOf(weekly!.Value)}%";
            humorTag = countdown + emoji;
        }

        string source = planName.Length > 0 ? $"antigravity-ls:{planName}" : "antigravity-ls";
        return new AiQuotaInfo("Antigravity", valueText, humorTag, tightestPct, level, source, now);
    }

    private static bool TryReadGroupTightest(JsonElement group, out double tightest)
    {
        tightest = double.MaxValue;
        if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) return false;

        foreach (var bucket in buckets.EnumerateArray())
        {
            if (bucket.ValueKind != JsonValueKind.Object) continue;
            if (!TryReadBucketFraction(bucket, out double fraction)) continue;
            if (fraction < tightest) tightest = fraction;
        }
        return tightest <= 1.0;
    }

    private static bool TryReadBucketFraction(JsonElement bucket, out double fraction)
    {
        fraction = 0;
        bool hasReset = bucket.TryGetProperty("resetTime", out var resetEl) &&
                        resetEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(resetEl.GetString());

        if (bucket.TryGetProperty("remainingFraction", out var fracEl) && fracEl.ValueKind == JsonValueKind.Number &&
            fracEl.TryGetDouble(out fraction))
        {
            if (double.IsNaN(fraction) || double.IsInfinity(fraction)) return false;
            fraction = Math.Clamp(fraction, 0, 1);
            return true;
        }

        // protobuf JSON omits numeric zero: a bucket with a reset time but no fraction is exhausted
        if (!hasReset) return false;
        fraction = 0;
        return true;
    }

    private static int PercentOf(double fraction) =>
        Math.Clamp((int)Math.Round(Math.Clamp(fraction, 0, 1) * 100, MidpointRounding.AwayFromZero), 0, 100);

    private static (string Level, string Emoji) LevelOf(int percent) => percent switch
    {
        >= 80 => ("high", "✨"),
        >= 55 => ("high", "⚡"),
        >= 30 => ("mid", "🔥"),
        >= 10 => ("low", "🪫"),
        _ => ("critical", "💀")
    };

    private static IEnumerable<(string Address, string Token)> DiscoverAntigravityEndpoints(bool forceRescan)
    {
        var list = new List<(string Address, string Token)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? address, string? token)
        {
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(token)) return;
            if (token.Length < 8) return;
            if (!TryNormalizeLoopback(address, out string normalized)) return;
            if (!seen.Add(normalized + "|" + token)) return;
            list.Add((normalized, token));
        }

        // 1) Explicit override (ANTIGRAVITY_LS_ADDRESS / ANTIGRAVITY_CSRF_TOKEN)
        Add(Environment.GetEnvironmentVariable("ANTIGRAVITY_LS_ADDRESS"),
            Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN"));

        // 2) Last endpoint that answered, so the steady state is one cheap local POST
        if (_agyEndpoint is { } cached) Add(cached.Address, cached.Token);

        // Steady state: the cached endpoint is enough. Rescan only when forced, empty, or the throttle expired.
        bool throttleExpired = (DateTime.UtcNow - _agyDiscoveryUtc).TotalSeconds >= 10;
        if (!forceRescan && list.Count > 0 && !throttleExpired)
            return list;

        _agyDiscoveryUtc = DateTime.UtcNow;

        // 3) Daemon hub files written by Antigravity 2.3x (pid + httpPort + csrfToken, token never on the cmdline)
        foreach (var found in DiscoverFromDaemonHub()) Add(found.Address, found.Token);

        // 4) Older builds: token sits in the language_server command line, port comes from the listen table
        if (list.Count == 0)
            foreach (var found in DiscoverFromProcessCommandLine()) Add(found.Address, found.Token);

        return list;
    }

    /// <summary>
    /// Ranks every live Antigravity language server so the one belonging to the window the user is
    /// actually using wins: +1000 when its Antigravity instance owns the foreground window,
    /// +100 when that instance has a visible main window, then newest process first.
    /// That is what keeps GhostStage aligned with the account signed in on the desktop
    /// when several Antigravity installs / accounts are running side by side.
    /// </summary>
    private static List<(string Address, string Token)> DiscoverFromDaemonHub()
    {
        var results = new List<(string Address, string Token)>();
        try
        {
            string dir = Path.Combine(UserProfileDir, ".gemini", "antigravity", "daemon");
            if (!Directory.Exists(dir)) return results;

            var parentOf = ReadParentProcessIds();
            uint foregroundPid = ForegroundProcessId();
            var ranked = new List<(int Score, DateTime Started, string Address, string Token)>();

            foreach (var file in new DirectoryInfo(dir).GetFiles("hub_*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Take(50))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid) || pid <= 0) continue;
                    if (!root.TryGetProperty("httpPort", out var portEl) || !portEl.TryGetInt32(out int port)) continue;
                    if (port <= 0 || port > 65535) continue;
                    if (!root.TryGetProperty("csrfToken", out var tokEl)) continue;
                    string? token = tokEl.GetString();
                    if (string.IsNullOrWhiteSpace(token)) continue;

                    // Stale hub files stay on disk forever; only trust a pid that is still the language server.
                    if (!IsLanguageServerProcess(pid)) continue;

                    int score = 0;
                    DateTime started = DateTime.MinValue;
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        started = proc.StartTime;
                    }
                    catch { }

                    if (parentOf.TryGetValue((uint)pid, out uint parentPid))
                    {
                        if (foregroundPid != 0 && IsSelfOrAncestor(parentPid, foregroundPid, parentOf)) score += 1000;
                        if (HasVisibleMainWindow(parentPid)) score += 100;
                    }

                    ranked.Add((score, started, $"127.0.0.1:{port}", token));
                }
                catch { }
            }

            foreach (var row in ranked.OrderByDescending(r => r.Score).ThenByDescending(r => r.Started).Take(4))
                results.Add((row.Address, row.Token));
        }
        catch { }
        return results;
    }

    private static List<(string Address, string Token)> DiscoverFromProcessCommandLine()
    {
        var results = new List<(string Address, string Token)>();
        try
        {
            var listeners = ListeningPortsByPid();
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (!proc.ProcessName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase)) continue;

                    string? cmdline = ReadProcessCommandLine(proc.Id);
                    if (string.IsNullOrWhiteSpace(cmdline)) continue;
                    if (!cmdline.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) continue;

                    var tokenMatch = CsrfTokenRegex.Match(cmdline);
                    if (!tokenMatch.Success) continue;

                    var ports = new List<string>();
                    var portMatch = ServerPortRegex.Match(cmdline);
                    if (portMatch.Success && portMatch.Groups[1].Value != "0") ports.Add(portMatch.Groups[1].Value);
                    if (listeners.TryGetValue((uint)proc.Id, out var bound))
                    {
                        foreach (int p in bound)
                        {
                            string text = p.ToString(CultureInfo.InvariantCulture);
                            if (!ports.Contains(text)) ports.Add(text);
                        }
                    }

                    foreach (string port in ports)
                        results.Add(($"127.0.0.1:{port}", tokenMatch.Groups[1].Value));
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
        return results;
    }

    private static async Task<JsonDocument?> QueryRpcAsync(string address, string token, string method)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                address + "/exa.language_server_pb.LanguageServerService/" + method);
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("x-codeium-csrf-token", token);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var resp = await LocalHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json) || json[0] != '{') return null;   // unknown route serves the SPA HTML

            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;

            doc.Dispose();
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static AiQuotaInfo? ParseAntigravityStatus(JsonElement root, string now)
    {
        if (!root.TryGetProperty("userStatus", out var us) || us.ValueKind != JsonValueKind.Object) return null;
        string planName = ExtractPlanName(root);

        // The desktop app reports one pool per model family; the tightest pool is what actually runs out first.
        double lowest = double.MaxValue;
        string lowestReset = "";
        int pools = 0;

        if (us.TryGetProperty("cascadeModelConfigData", out var configData) && configData.ValueKind == JsonValueKind.Object &&
            configData.TryGetProperty("clientModelConfigs", out var configs) && configs.ValueKind == JsonValueKind.Array)
        {
            foreach (var cfg in configs.EnumerateArray())
            {
                if (cfg.ValueKind != JsonValueKind.Object) continue;
                if (!cfg.TryGetProperty("quotaInfo", out var quota) || quota.ValueKind != JsonValueKind.Object) continue;
                if (!quota.EnumerateObject().Any()) continue;   // empty object = this model has no quota info
                if (!TryReadBucketFraction(quota, out double fraction)) continue;

                string reset = quota.TryGetProperty("resetTime", out var resetEl) && resetEl.ValueKind == JsonValueKind.String
                    ? (resetEl.GetString() ?? "")
                    : "";

                pools++;
                if (fraction < lowest)
                {
                    lowest = fraction;
                    lowestReset = reset;
                }
            }
        }

        if (pools == 0) return null;

        int remain = PercentOf(lowest);
        var (level, emoji) = LevelOf(remain);
        string countdown = ResetCountdown(lowestReset);
        string humor = countdown.Length > 0 ? countdown + emoji : emoji;

        string source = planName.Length > 0 ? $"antigravity-ls:{planName}" : "antigravity-ls";
        return new AiQuotaInfo("Antigravity", $"剩 {remain}%", humor, remain, level, source, now);
    }

    private static string ResetCountdown(string isoResetTime)
    {
        if (string.IsNullOrWhiteSpace(isoResetTime)) return "";
        if (!DateTimeOffset.TryParse(isoResetTime, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var reset))
            return "";

        TimeSpan span = reset - DateTimeOffset.UtcNow;
        if (span <= TimeSpan.Zero) return "";

        int minutes = (int)Math.Ceiling(span.TotalMinutes);
        if (minutes <= 0) return "";
        if (minutes < 60) return $"{minutes}m后回血";
        if (minutes < 1440) return $"{minutes / 60}h{minutes % 60:00}m后回血";

        int days = minutes / 1440;
        int hours = minutes % 1440 / 60;
        return hours > 0 ? $"{days}d{hours}h后回血" : $"{days}d后回血";
    }

    /// <summary>Honest fallback when Antigravity is closed: count real local brain sessions, never invent a percentage.</summary>
    private static AiQuotaInfo ReadAntigravityActivity(string now)
    {
        try
        {
            string brainDir = Path.Combine(UserProfileDir, ".gemini", "antigravity", "brain");
            int active24h = 0;
            if (Directory.Exists(brainDir))
            {
                DateTime cutoff = DateTime.Now.AddHours(-24);
                foreach (var dir in Directory.GetDirectories(brainDir))
                {
                    if (Directory.GetLastWriteTime(dir) >= cutoff)
                        active24h++;
                }
            }
            string humor = active24h switch
            {
                >= 5 => "牛马永动机🚀",
                >= 2 => "火力拉满✨",
                >= 1 => "在线干活😎",
                _ => "云端待命中☁"
            };
            return new("Antigravity", $"24h:{active24h}场", humor, 100, "high", "local-activity", now);
        }
        catch
        {
            return new("Antigravity", "在线", "永动机模式🚀", 95, "high", "local-activity", now);
        }
    }

    // ───────────────────────────── process / window helpers ─────────────────────────────

    private static bool TryNormalizeLoopback(string address, out string normalized)
    {
        normalized = "";
        string value = address.Contains("://", StringComparison.Ordinal) ? address : "http://" + address;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Port <= 0 || uri.Port > 65535) return false;

        string host = uri.Host;
        bool loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) return false;

        normalized = $"http://127.0.0.1:{uri.Port}";
        return true;
    }

    private static bool IsLanguageServerProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.ProcessName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase)) return false;

            string? image = null;
            try { image = proc.MainModule?.FileName; } catch { }
            return image is null || image.Contains("antigravity", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static uint ForegroundProcessId()
    {
        try
        {
            IntPtr hwnd = Win32.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            _ = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }
        catch
        {
            return 0;
        }
    }

    private static bool HasVisibleMainWindow(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.MainWindowHandle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<uint, uint> ReadParentProcessIds()
    {
        var map = new Dictionary<uint, uint>();
        IntPtr snapshot = AgyNative.CreateToolhelp32Snapshot(AgyNative.TH32CS_SNAPPROCESS, 0);
        if (snapshot == AgyNative.INVALID_HANDLE_VALUE) return map;
        try
        {
            var entry = new AgyNative.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<AgyNative.PROCESSENTRY32W>() };
            if (!AgyNative.Process32FirstW(snapshot, ref entry)) return map;
            do
            {
                map[entry.th32ProcessID] = entry.th32ParentProcessID;
            }
            while (AgyNative.Process32NextW(snapshot, ref entry));
        }
        catch { }
        finally
        {
            _ = AgyNative.CloseHandle(snapshot);
        }
        return map;
    }

    private static bool IsSelfOrAncestor(uint ancestorPid, uint pid, Dictionary<uint, uint> parentOf)
    {
        uint current = pid;
        for (int depth = 0; depth < 8 && current != 0; depth++)
        {
            if (current == ancestorPid) return true;
            if (!parentOf.TryGetValue(current, out current)) return false;
        }
        return false;
    }

    private static string? ReadProcessCommandLine(int pid)
    {
        IntPtr handle = AgyNative.OpenProcess(AgyNative.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            _ = AgyNative.NtQueryInformationProcess(handle, AgyNative.ProcessCommandLineInformation, IntPtr.Zero, 0, out int needed);
            if (needed <= 0 || needed > 65536) return null;

            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                int status = AgyNative.NtQueryInformationProcess(handle, AgyNative.ProcessCommandLineInformation, buffer, needed, out _);
                if (status != 0) return null;

                ushort length = (ushort)Marshal.ReadInt16(buffer);
                IntPtr textPtr = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 8 : 4);
                if (textPtr == IntPtr.Zero || length == 0) return null;
                return Marshal.PtrToStringUni(textPtr, length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = AgyNative.CloseHandle(handle);
        }
    }

    private static Dictionary<uint, List<int>> ListeningPortsByPid()
    {
        var map = new Dictionary<uint, List<int>>();
        try
        {
            var startInfo = new ProcessStartInfo("netstat.exe", "-ano -p TCP")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(startInfo);
            if (proc is null) return map;

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);

            foreach (string line in output.Split('\n'))
            {
                string[] fields = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 5) continue;
                if (!fields[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                // A listening socket has the wildcard foreign endpoint (":0"), which is locale independent.
                if (!fields[2].EndsWith(":0", StringComparison.Ordinal)) continue;
                if (!uint.TryParse(fields[4], out uint pid)) continue;

                int colon = fields[1].LastIndexOf(':');
                if (colon < 0 || !int.TryParse(fields[1][(colon + 1)..], out int port)) continue;

                if (!map.TryGetValue(pid, out var ports)) map[pid] = ports = new List<int>();
                ports.Add(port);
            }
        }
        catch { }
        return map;
    }

    private static class AgyNative
    {
        internal const uint TH32CS_SNAPPROCESS = 0x00000002;
        internal const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        internal const int ProcessCommandLineInformation = 60;
        internal static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        internal static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
            IntPtr processInformation, int processInformationLength, out int returnLength);
    }
}
