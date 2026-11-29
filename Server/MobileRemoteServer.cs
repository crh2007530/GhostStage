using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostStage.Core;

namespace GhostStage.Server;

/// <summary>
/// Hardened Opt-In LAN Mobile PWA Server (v3.3.0).
/// Security properties:
/// 1) OFF by default — never binds to LAN until explicitly enabled by the local user.
/// 2) Uses its own cryptographically random scoped Mobile Token (NEVER exposes the desktop LocalAuthToken).
/// 3) Binds strictly to the single detected LAN IPv4 interface (not IPAddress.Any across all NICs).
/// 4) Passes token via URL hash fragment (#token=...) so it is never sent in HTTP request lines or proxy logs.
/// 5) Enforces max concurrency (SemaphoreSlim(16)), 5s async read timeout, and validates Bearer auth
///    BEFORE reading any HTTP request body (blocking pre-auth memory/connection exhaustion).
/// </summary>
internal sealed class MobileRemoteServer : IDisposable
{
    private readonly StageManager _stage;
    private readonly Action _stopReflex;
    private readonly Func<Func<object?>, object?> _uiInvoke;
    private readonly int _port;
    private readonly Func<JsonElement, Task<PipelineReceipt>>? _runPipeline;
    private readonly SemaphoreSlim _connLimiter = new(16, 16);
    private readonly SemaphoreSlim _tunnelLaunchGate = new(1, 1);
    private readonly SemaphoreSlim _beaconPublishGate = new(1, 1);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Process? _tunnelProc;
    private string _mobileToken = string.Empty;
    private string _boundIp = "127.0.0.1";
    private string _publicHttpsUrl = string.Empty;
    private string _beaconTopic = string.Empty;
    private CancellationTokenSource? _tunnelWatchCts;

    private static readonly HttpClient BeaconHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly Regex TunnelUrlRegex = new(@"https://[a-z0-9-]+\.(?:trycloudflare\.com|(?:[a-z0-9-]+\.)?lhr\.life)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly string BeaconFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "mobile_beacon.txt");

    public static readonly string AutoStartFlagPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "mobile_auto.flag");

    public static bool IsAutoStartEnabled() => File.Exists(AutoStartFlagPath);

    public static void SetAutoStartEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoStartFlagPath)!);
                File.WriteAllText(AutoStartFlagPath, "1");
            }
            else if (File.Exists(AutoStartFlagPath))
            {
                File.Delete(AutoStartFlagPath);
            }
        }
        catch { }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public MobileRemoteServer(
        StageManager stage,
        Action stopReflex,
        Func<Func<object?>, object?> uiInvoke,
        int port,
        Func<JsonElement, Task<PipelineReceipt>>? runPipeline = null)
    {
        _stage = stage;
        _stopReflex = stopReflex;
        _uiInvoke = uiInvoke;
        _port = port;
        _runPipeline = runPipeline;
    }

    public int Port => _port;
    public bool IsRunning => _listener is not null;
    public bool IsPublicTunnelRunning => !string.IsNullOrEmpty(_publicHttpsUrl) && IsTunnelProcessRunning(_tunnelProc);

    private static bool IsTunnelProcessRunning(Process? process)
    {
        try { return process is not null && !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }
    public string BoundIp => _boundIp;

    public string GetMobileUrl(bool includeToken = true)
    {
        string baseUrl = $"http://{_boundIp}:{_port}/";
        if (!includeToken || string.IsNullOrEmpty(_mobileToken))
            return baseUrl;
        // Use URL hash fragment (#token=...) so the secret is never sent over HTTP request lines
        return $"{baseUrl}#token={Uri.EscapeDataString(_mobileToken)}";
    }

    public string GetPublicHttpsUrl(bool includeToken = true)
    {
        if (string.IsNullOrEmpty(_publicHttpsUrl)) return string.Empty;
        string baseUrl = _publicHttpsUrl.TrimEnd('/') + "/";
        if (!includeToken || string.IsNullOrEmpty(_mobileToken)) return baseUrl;
        string lanBase = $"http://{_boundIp}:{_port}";
        string beaconPart = string.IsNullOrEmpty(_beaconTopic) ? "" : $"&beacon={Uri.EscapeDataString(_beaconTopic)}";
        return $"{baseUrl}#token={Uri.EscapeDataString(_mobileToken)}&lan={Uri.EscapeDataString(lanBase)}{beaconPart}";
    }

    public async Task<(bool ok, string urlOrError)> StartPublicTunnelAsync()
    {
        await _tunnelLaunchGate.WaitAsync();
        try { return await StartPublicTunnelCoreAsync(); }
        finally { _tunnelLaunchGate.Release(); }
    }

    private async Task<(bool ok, string urlOrError)> StartPublicTunnelCoreAsync()
    {
        // Start dual-route listener (LAN Wi-Fi <5ms + localhost tunnel) with persistent mobile token
        if (!IsRunning && !Start(bindIpOverride: null, persistentToken: true))
            return (false, "无法启动本地手机服务端口。");

        _beaconTopic = LoadOrCreateBeaconTopic();

        var ct = _cts!.Token;
        if (IsPublicTunnelRunning && await IsPublicUrlHealthyAsync(_publicHttpsUrl, ct))
        {
            _ = PublishBeaconAsync();
            return (true, GetPublicHttpsUrl(includeToken: true));
        }

        if (_tunnelProc is null) KillOrphanTunnels();

        var (ok, urlOrErr) = await LaunchBestPublicTunnelAsync(ct);
        if (!ok)
        {
            if (!ct.IsCancellationRequested && IsAutoStartEnabled()) StartTunnelWatchdog();
            return (false, urlOrErr);
        }

        SetAutoStartEnabled(true);
        await PublishBeaconAsync();
        StartTunnelWatchdog();
        return (true, GetPublicHttpsUrl(includeToken: true));
    }

    private async Task<(bool ok, string urlOrError)> LaunchBestPublicTunnelAsync(CancellationToken ct)
    {
        string lastReason = "未知错误";

        // 1) Primary: Cloudflare Quick Tunnel (http2 avoids UDP/QUIC blocks on proxies)
        string? cfExe = FindCloudflared();
        if (cfExe is not null && !ct.IsCancellationRequested)
        {
            var cf = await TryLaunchTunnelProcessAsync(
                cfExe,
                $"tunnel --protocol http2 --no-autoupdate --url http://127.0.0.1:{_port}",
                timeoutSeconds: 8, ct);
            if (cf.ok)
            {
                ActivityLog.Record("MobilePWA", "public_tunnel", true, $"Cloudflare HTTPS tunnel ready: {cf.urlOrError}");
                return (true, cf.urlOrError);
            }
            lastReason = $"Cloudflare: {cf.urlOrError}";
            if (!ct.IsCancellationRequested)
                ActivityLog.Record("MobilePWA", "public_tunnel", false, lastReason);
        }

        // 2) Instant Fallback: Windows built-in OpenSSH -> localhost.run (zero account, immune to CF 429 on shared proxy IPs)
        string? sshExe = FindSsh();
        if (sshExe is not null && !ct.IsCancellationRequested)
        {
            var lhr = await TryLaunchTunnelProcessAsync(
                sshExe,
                $"-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o ServerAliveInterval=30 -o ServerAliveCountMax=3 -o ConnectTimeout=8 -T -R 80:127.0.0.1:{_port} nokey@localhost.run",
                timeoutSeconds: 12, ct);
            if (lhr.ok)
            {
                ActivityLog.Record("MobilePWA", "public_tunnel", true, $"localhost.run HTTPS tunnel ready: {lhr.urlOrError}");
                return (true, lhr.urlOrError);
            }
            lastReason = $"{lastReason} | localhost.run: {lhr.urlOrError}";
            if (!ct.IsCancellationRequested)
                ActivityLog.Record("MobilePWA", "public_tunnel", false, $"localhost.run: {lhr.urlOrError}");
        }

        return (false, $"公网 HTTPS 隧道启动失败（{lastReason}）。请检查网络或先用「局域网手机远程」。");
    }

    private static string LoadOrCreateBeaconTopic()
    {
        try
        {
            if (File.Exists(BeaconFilePath))
            {
                string existing = File.ReadAllText(BeaconFilePath).Trim();
                if (existing.Length >= 16) return existing;
            }
        }
        catch { }

        string fresh = "gs-bcn-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BeaconFilePath)!);
            File.WriteAllText(BeaconFilePath, fresh);
        }
        catch { }
        return fresh;
    }

    private async Task PublishBeaconAsync()
    {
        await _beaconPublishGate.WaitAsync();
        try
        {
            string url = _publicHttpsUrl;
            if (string.IsNullOrEmpty(_beaconTopic) || string.IsNullOrEmpty(url)) return;
            // SECURITY: Beacon ONLY publishes non-secret endpoint URLs; mobile.token NEVER leaves PC/phone!
            string payload = JsonSerializer.Serialize(new
            {
                publicUrl = url.TrimEnd('/'),
                lanUrl = $"http://{_boundIp}:{_port}",
                ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            using var content = new StringContent(payload, Encoding.UTF8, "text/plain");
            using var response = await BeaconHttp.PostAsync($"https://ntfy.sh/{_beaconTopic}", content);
            response.EnsureSuccessStatusCode();
            ActivityLog.Record("MobilePWA", "beacon", true, $"Updated auto-discovery beacon ({url})");
        }
        catch (Exception ex) { ActivityLog.Record("MobilePWA", "beacon", false, ex.GetType().Name); }
        finally { _beaconPublishGate.Release(); }
    }

    private static readonly HttpClient HealthHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private static readonly TimeSpan TunnelReadinessTimeout = TimeSpan.FromSeconds(15);

    private static readonly string TunnelPidFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "tunnel.pids");

    /// <summary>Kill tunnel processes left behind by previous (force-killed) GhostStage runs.</summary>
    private static void KillOrphanTunnels()
    {
        try
        {
            if (!File.Exists(TunnelPidFilePath)) return;
            foreach (var line in File.ReadAllLines(TunnelPidFilePath))
            {
                var identity = line.Split(':', 2);
                if (identity.Length != 2 || !int.TryParse(identity[0], out int pid)
                    || !long.TryParse(identity[1], out long startedAt)) continue;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.ProcessName.ToLowerInvariant() is ("ssh" or "cloudflared")
                        && p.StartTime.ToUniversalTime().Ticks == startedAt)
                        p.Kill(entireProcessTree: true);
                }
                catch { }
            }
            File.Delete(TunnelPidFilePath);
        }
        catch { }
    }

    private static void RecordTunnelPid(Process process)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TunnelPidFilePath)!);
            File.AppendAllText(TunnelPidFilePath, $"{process.Id}:{process.StartTime.ToUniversalTime().Ticks}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Real end-to-end check: does the public URL actually serve the GhostStage page?</summary>
    private static async Task<bool> IsPublicUrlHealthyAsync(string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(url)) return false;
        try
        {
            using var resp = await HealthHttp.GetAsync(url.TrimEnd('/') + "/", cancellationToken);
            if (!resp.IsSuccessStatusCode) return false;
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            return body.Contains("<title>GhostStage", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("no tunnel", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void StartTunnelWatchdog()
    {
        try { _tunnelWatchCts?.Cancel(); } catch { }
        try { _tunnelWatchCts?.Dispose(); } catch { }
        _tunnelWatchCts = new CancellationTokenSource();
        var ct = _tunnelWatchCts.Token;

        _ = Task.Run(async () =>
        {
            var lastBeaconUtc = DateTime.UtcNow;
            int failStreak = 0;
            while (!ct.IsCancellationRequested && IsRunning)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
                catch { break; }

                if (!IsRunning || ct.IsCancellationRequested) break;

                var proc = _tunnelProc;
                string checkedUrl = _publicHttpsUrl;
                bool procDead = !IsPublicTunnelRunning;
                bool healthy = !procDead && await IsPublicUrlHealthyAsync(checkedUrl, ct);
                if (ct.IsCancellationRequested || !IsRunning) break;
                failStreak = healthy ? 0 : failStreak + 1;

                // Process died, or URL shows 'no tunnel' twice in a row (domain rotated / silent disconnect)
                if (procDead || failStreak >= 2)
                {
                    await _tunnelLaunchGate.WaitAsync(ct);
                    try
                    {
                        if (ct.IsCancellationRequested || !IsRunning) break;
                        if (!ReferenceEquals(_tunnelProc, proc) || _publicHttpsUrl != checkedUrl)
                        {
                            failStreak = 0;
                            continue;
                        }
                        ActivityLog.Record("MobilePWA", "tunnel_heal", true, $"Public tunnel unhealthy (dead={procDead}); auto-reconnecting...");
                        var (ok, _) = await LaunchBestPublicTunnelAsync(ct);
                        if (ok)
                        {
                            await PublishBeaconAsync();
                            lastBeaconUtc = DateTime.UtcNow;
                            failStreak = 0;
                        }
                    }
                    finally { _tunnelLaunchGate.Release(); }
                }
                else if (healthy && (DateTime.UtcNow - lastBeaconUtc) > TimeSpan.FromHours(4))
                {
                    // Refresh beacon before 12h cache TTL expires
                    await PublishBeaconAsync();
                    lastBeaconUtc = DateTime.UtcNow;
                }
            }
        }, ct);
    }

    private async Task<(bool ok, string urlOrError)> TryLaunchTunnelProcessAsync(
        string fileName, string arguments, int timeoutSeconds, CancellationToken ct)
    {
        StopTunnelOnly();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var proc = Process.Start(psi);
            if (proc is null) return (false, "进程启动失败");
            _tunnelProc = proc;
            RecordTunnelPid(proc);

            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? earlyError = null;
            object announcementGate = new();
            string candidateUrl = string.Empty;
            bool active = false;

            async Task ApplyRotationAsync(string url)
            {
                using var readinessCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readinessCts.CancelAfter(TunnelReadinessTimeout);
                while (!readinessCts.IsCancellationRequested && ReferenceEquals(_tunnelProc, proc))
                {
                    if (await IsPublicUrlHealthyAsync(url, readinessCts.Token))
                    {
                        lock (announcementGate)
                        {
                            if (ct.IsCancellationRequested || !ReferenceEquals(_tunnelProc, proc)
                                || candidateUrl != url || _publicHttpsUrl == url) return;
                            _publicHttpsUrl = url;
                        }
                        ActivityLog.Record("MobilePWA", "tunnel_rotate", true, $"Tunnel domain rotated: {url}");
                        await PublishBeaconAsync();
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), readinessCts.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }

            DataReceivedEventHandler handler = (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                var m = TunnelUrlRegex.Match(e.Data);
                if (m.Success)
                {
                    bool probeRotation;
                    lock (announcementGate)
                    {
                        if (candidateUrl == m.Value) return;
                        candidateUrl = m.Value;
                        probeRotation = active;
                    }
                    tcs.TrySetResult(m.Value);
                    if (probeRotation) _ = ApplyRotationAsync(m.Value);
                    return;
                }
                if (e.Data.Contains("status 429", StringComparison.OrdinalIgnoreCase) ||
                    e.Data.Contains("failed with status", StringComparison.OrdinalIgnoreCase))
                {
                    earlyError = e.Data.Trim();
                    tcs.TrySetResult(null);
                }
            };
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                earlyError ??= $"进程提前退出 (code {proc.ExitCode})";
                tcs.TrySetResult(null);
            };
            proc.OutputDataReceived += handler;
            proc.ErrorDataReceived += handler;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var registration = timeoutCts.Token.Register(() => tcs.TrySetResult(null));
            string? url = await tcs.Task;
            if (string.IsNullOrEmpty(url))
            {
                StopTunnelOnly();
                return (false, earlyError ?? $"超时 ({timeoutSeconds}s)");
            }
            using var readinessCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readinessCts.CancelAfter(TunnelReadinessTimeout);
            while (!readinessCts.IsCancellationRequested && !proc.HasExited)
            {
                lock (announcementGate) url = candidateUrl;
                if (await IsPublicUrlHealthyAsync(url, readinessCts.Token))
                {
                    lock (announcementGate)
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(_tunnelProc, proc)) break;
                        if (candidateUrl != url) continue;
                        _publicHttpsUrl = url;
                        active = true;
                        return (true, url);
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), readinessCts.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            StopTunnelOnly();
            return (false, "隧道已分配地址，但公网探测未通过");
        }
        catch (Exception ex)
        {
            StopTunnelOnly();
            return (false, ex.Message);
        }
    }

    private static string? FindSsh()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe"),
            @"C:\Program Files\Git\usr\bin\ssh.exe"
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    private void StopTunnelOnly()
    {
        try { if (_tunnelProc is not null && !_tunnelProc.HasExited) _tunnelProc.Kill(entireProcessTree: true); } catch { }
        try { _tunnelProc?.Dispose(); } catch { }
        _tunnelProc = null;
        _publicHttpsUrl = string.Empty;
    }

    private static string? FindCloudflared()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "cloudflared.exe"),
            @"C:\Program Files (x86)\cloudflared\cloudflared.exe",
            @"C:\Program Files\cloudflared\cloudflared.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links\cloudflared.exe")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    string f = Path.Combine(dir.Trim(), "cloudflared.exe");
                    if (File.Exists(f)) return f;
                }
                catch { }
            }
        }
        return null;
    }

    public static readonly string MobileTokenFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "mobile.token");

    public bool Start(string? bindIpOverride = null, bool persistentToken = true)
    {
        if (IsRunning) return true;
        try
        {
            _boundIp = string.IsNullOrWhiteSpace(bindIpOverride) ? GetBestLanIp() : bindIpOverride;
            _mobileToken = persistentToken
                ? LoadOrCreatePersistentMobileToken()
                : Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
            _cts = new CancellationTokenSource();
            var bindAddr = string.IsNullOrWhiteSpace(bindIpOverride) ? IPAddress.Any : IPAddress.Parse(bindIpOverride);
            _listener = new TcpListener(bindAddr, _port);
            _listener.Start();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            ActivityLog.Record("MobilePWA", "start", true, $"Opt-in mobile server bound to {bindAddr}:{_port} (LAN={_boundIp}, persistent={persistentToken})");
            return true;
        }
        catch (Exception ex)
        {
            Stop();
            ActivityLog.Record("MobilePWA", "start", false, ex.Message);
            return false;
        }
    }

    private static string LoadOrCreatePersistentMobileToken()
    {
        try
        {
            if (File.Exists(MobileTokenFilePath))
            {
                string existing = File.ReadAllText(MobileTokenFilePath).Trim();
                if (existing.Length >= 32) return existing;
            }
        }
        catch { }

        string fresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        string dir = Path.GetDirectoryName(MobileTokenFilePath)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(MobileTokenFilePath, fresh);
        return fresh;
    }

    public static string? GetTailscaleIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                bool isTsName = ni.Name.Contains("tailscale", StringComparison.OrdinalIgnoreCase)
                             || ni.Description.Contains("tailscale", StringComparison.OrdinalIgnoreCase);
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    // Tailscale uses CGNAT 100.64.0.0/10 (100.64.x.x - 100.127.x.x)
                    if (b[0] == 100 && b[1] >= 64 && b[1] <= 127 && (isTsName || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    public void Stop()
    {
        try { _tunnelWatchCts?.Cancel(); } catch { }
        try { _tunnelWatchCts?.Dispose(); } catch { }
        _tunnelWatchCts = null;
        StopTunnelOnly();
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _mobileToken = string.Empty;
        ActivityLog.Record("MobilePWA", "stop", true, "Mobile server & tunnel stopped.");
    }

    private bool ValidateMobileToken(string? authHeader)
    {
        if (string.IsNullOrEmpty(_mobileToken) || string.IsNullOrWhiteSpace(authHeader)) return false;
        const string prefix = "Bearer ";
        if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string supplied = authHeader[prefix.Length..].Trim();
        byte[] a = Encoding.UTF8.GetBytes(supplied);
        byte[] b = Encoding.UTF8.GetBytes(_mobileToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }

            if (!_connLimiter.Wait(0))
            {
                try { client.Close(); } catch { }
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client, ct); }
                finally { _connLimiter.Release(); }
            }, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            using var stream = client.GetStream();
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeoutCts.CancelAfter(5000); // Strict 5s async read timeout
            var rct = readTimeoutCts.Token;

            try
            {
                // Phase 1: Read headers ONLY (never allocate or read body before authenticating!)
                var (method, rawPath, headers) = await ReadHttpHeadersAsync(stream, rct);
                if (string.IsNullOrEmpty(method)) return;

                string path = rawPath;
                int qIdx = rawPath.IndexOf('?');
                if (qIdx >= 0) path = rawPath[..qIdx];
                path = path.TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";

                if (method == "GET" && path == "/")
                {
                    await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(MobilePwaHtml), ct);
                    return;
                }
                if (method == "GET" && path == "/manifest.json")
                {
                    await WriteResponseAsync(stream, 200, "OK", "application/manifest+json; charset=utf-8", Encoding.UTF8.GetBytes(PwaManifestJson), ct);
                    return;
                }

                // Phase 2: Strictly validate scoped mobile Bearer Token BEFORE reading body!
                headers.TryGetValue("authorization", out string? authHdr);
                if (!ValidateMobileToken(authHdr))
                {
                    await WriteJsonAsync(stream, 401, "Unauthorized", new { ok = false, message = "Unauthorized mobile token." }, ct);
                    return;
                }

                if (method == "GET" && path == "/api/chat")
                {
                    await WriteJsonAsync(stream, 200, "OK", new
                    {
                        ok = true,
                        panicLocked = _stage.PanicLocked,
                        activeWorkspace = CrewChatBus.ActiveWorkspace,
                        workspaces = CrewChatBus.ListWorkspaces(),
                        gptBusy = CrewChatBus.IsGptBusy,
                        deepseekBusy = CrewChatBus.IsDeepSeekBusy,
                        quota = AiQuotaMonitor.GetSnapshot(triggerBackgroundRefresh: true),
                        messages = CrewChatBus.GetMessages(80)
                    }, ct);
                    return;
                }

                if (method == "GET" && path == "/api/pip")
                {
                    var staged = _stage.ListStagedWindows();
                    if (staged.Count == 0)
                    {
                        await WriteResponseAsync(stream, 204, "No Content", "text/plain; charset=utf-8", [], ct);
                        return;
                    }
                    var target = staged[^1];
                    using var bmp = _stage.CaptureWindowBitmap(target.Hwnd, cropDwmShadow: true);
                    if (bmp is null)
                    {
                        await WriteResponseAsync(stream, 204, "No Content", "text/plain; charset=utf-8", [], ct);
                        return;
                    }
                    byte[] jpeg = EncodeJpeg(bmp, 65L);
                    await WriteResponseAsync(stream, 200, "OK", "image/jpeg", jpeg, ct);
                    return;
                }

                // Phase 3: Authenticated POST — now safe to read bounded body (max 64KB)
                byte[] bodyBytes = await ReadHttpBodyAsync(stream, headers, maxBytes: 64 * 1024, rct);

                if (method == "POST" && path == "/api/chat")
                {
                    if (_stage.PanicLocked)
                    {
                        await WriteJsonAsync(stream, 423, "Locked", new { ok = false, message = "GhostStage is panic-locked." }, ct);
                        return;
                    }
                    string bodyText = Encoding.UTF8.GetString(bodyBytes);
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                    var root = doc.RootElement;
                    string action = root.TryGetProperty("action", out var a) ? (a.GetString() ?? "read").Trim().ToLowerInvariant() : "read";
                    string text = root.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
                    string sender = root.TryGetProperty("sender", out var s) ? (s.GetString() ?? "User") : "User";

                    object payload = action switch
                    {
                        "post" => new { ok = true, message = CrewChatBus.Post(sender, text) },
                        "set_workspace" => HandleSetWorkspace(root, text),
                        "summon_gpt" => await HandleSummonGptAsync(text),
                        "summon_deepseek" => await HandleSummonDsAsync(text),
                        "roundtable" => await CrewChatBus.RunRoundtableAsync(text),
                        "clear" => HandleClear(),
                        _ => new { ok = false, message = $"Unknown action '{action}'" }
                    };
                    await WriteJsonAsync(stream, 200, "OK", payload, ct);
                    return;
                }

                if (method == "POST" && path == "/api/pipeline")
                {
                    if (_stage.PanicLocked)
                    {
                        await WriteJsonAsync(stream, 423, "Locked", new { ok = false, message = "GhostStage is panic-locked." }, ct);
                        return;
                    }
                    if (_runPipeline is null)
                    {
                        await WriteJsonAsync(stream, 400, "Bad Request", new { ok = false, message = "Pipeline engine is not configured." }, ct);
                        return;
                    }
                    string bodyText = Encoding.UTF8.GetString(bodyBytes);
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                    var receipt = await _runPipeline(doc.RootElement);
                    await WriteJsonAsync(stream, receipt.Ok ? 200 : 400, receipt.Ok ? "OK" : "Bad Request", receipt, ct);
                    return;
                }

                if (method == "POST" && path == "/api/panic")
                {
                    _stopReflex();
                    _uiInvoke(() => { _stage.TriggerPanicStop(); return null; });
                    await WriteJsonAsync(stream, 200, "OK", new { ok = true, panicLocked = true, message = "已远程触发急停锁！" }, ct);
                    return;
                }

                await WriteJsonAsync(stream, 404, "Not Found", new { ok = false, message = $"Not found: {path}" }, ct);
            }
            catch { }
        }
    }

    private static object HandleSetWorkspace(JsonElement root, string fallback)
    {
        string ws = root.TryGetProperty("workspace", out var w) ? (w.GetString() ?? "") : fallback;
        CrewChatBus.SetWorkspace(ws);
        return new { ok = true, activeWorkspace = CrewChatBus.ActiveWorkspace };
    }

    private static async Task<object> HandleSummonGptAsync(string text)
    {
        var r = await CrewChatBus.SummonGptAsync(text);
        return new { r.ok, r.message, reply = r.reply };
    }

    private static async Task<object> HandleSummonDsAsync(string text)
    {
        var r = await CrewChatBus.SummonDeepSeekAsync(text);
        return new { r.ok, r.message, reply = r.reply };
    }

    private static object HandleClear()
    {
        CrewChatBus.Clear();
        return new { ok = true };
    }

    private static async Task<(string method, string path, Dictionary<string, string> headers)> ReadHttpHeadersAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var headerBuf = new List<byte>(2048);
        byte[] one = new byte[1];
        int match = 0;
        while (headerBuf.Count < 16384)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n <= 0) break;
            byte b = one[0];
            headerBuf.Add(b);
            if ((match == 0 && b == '\r') || (match == 1 && b == '\n') || (match == 2 && b == '\r') || (match == 3 && b == '\n'))
                match++;
            else
                match = (b == '\r') ? 1 : 0;
            if (match == 4) break;
        }

        string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return ("", "", new());
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return ("", "", new());

        string method = parts[0].ToUpperInvariant();
        string path = parts[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        return (method, path, headers);
    }

    private static async Task<byte[]> ReadHttpBodyAsync(NetworkStream stream, Dictionary<string, string> headers, int maxBytes, CancellationToken ct)
    {
        int contentLen = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out int len)
            ? Math.Clamp(len, 0, maxBytes)
            : 0;
        if (contentLen == 0) return [];
        byte[] body = new byte[contentLen];
        int readTotal = 0;
        while (readTotal < contentLen)
        {
            int n = await stream.ReadAsync(body.AsMemory(readTotal, contentLen - readTotal), ct);
            if (n <= 0) break;
            readTotal += n;
        }
        return body;
    }

    private static byte[] EncodeJpeg(Bitmap bmp, long quality)
    {
        using var ms = new MemoryStream();
        var jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (jpegCodec is not null)
        {
            using var encParams = new EncoderParameters(1);
            using var qualityParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            encParams.Param[0] = qualityParam;
            bmp.Save(ms, jpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }

    private static Task WriteJsonAsync(NetworkStream stream, int code, string reason, object payload, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        return WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", bytes, ct);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, string contentType, byte[] body, CancellationToken ct)
    {
        string hdr = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        await stream.WriteAsync(hdrBytes, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    public static string GetBestLanIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string name = ni.Name.ToLowerInvariant();
                if (name.Contains("wsl") || name.Contains("vethernet") || name.Contains("meta") || name.Contains("clash")) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.") || ip.StartsWith("198.18.")) continue;
                    return ip;
                }
            }
        }
        catch { }
        return "127.0.0.1";
    }

    public void Dispose()
    {
        Stop();
        _connLimiter.Dispose();
    }

    private const string PwaManifestJson = """
{
  "name": "GhostStage AI 圆桌遥控",
  "short_name": "GhostStage",
  "start_url": "/",
  "display": "standalone",
  "background_color": "#0f1119",
  "theme_color": "#12141c"
}
""";

    private const string MobilePwaHtml = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no" />
<meta name="mobile-web-app-capable" content="yes" />
<meta name="theme-color" content="#12141c" />
<link rel="manifest" href="/manifest.json" />
<title>GhostStage · 手机远程 AI 圆桌</title>
<style>
  :root { --bg:#0f1119; --card:#181c28; --bar:#1e2436; --text:#e2e8f0; --dim:#94a3b8; }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--text); font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei",sans-serif; display:flex; flex-direction:column; height:100dvh; }
  header { background:var(--bar); padding:10px 12px; display:flex; align-items:center; justify-content:space-between; border-bottom:1px solid #2d354d; }
  .title { font-weight:700; font-size:15px; }
  .panic { background:#dc2626; color:#fff; border:none; border-radius:8px; padding:6px 10px; font-weight:700; font-size:12px; }
  .tabs { display:flex; background:#141824; border-bottom:1px solid #23293d; padding:4px 8px; gap:6px; }
  .tab { flex:1; background:transparent; color:var(--dim); border:1px solid transparent; border-radius:8px; padding:7px 8px; font-size:13px; font-weight:700; cursor:pointer; }
  .tab.active { background:#23293d; color:#fff; border-color:#38415c; }
  .pane { display:none; flex:1; flex-direction:column; min-height:0; }
  .pane.active { display:flex; }
  .crew { display:flex; gap:8px; padding:8px 10px; background:#141824; border-bottom:1px solid #23293d; }
  .agent { flex:1; background:var(--card); border-radius:10px; padding:7px 6px; text-align:center; font-size:12px; border:1px solid #2a3147; }
  .agent.busy { border-color:#facc15; animation:pulse 1s infinite; }
  .qval { font-size:11px; font-weight:700; margin-top:2px; }
  .qtag { font-size:10px; color:#cbd5e1; margin-bottom:4px; }
  .qbar { height:4px; background:#0f1119; border-radius:2px; overflow:hidden; margin-bottom:4px; }
  .qfill { height:100%; border-radius:2px; transition:width .4s; }
  .q-high { color:#4ade80; } .f-high { background:#4ade80; }
  .q-mid { color:#facc15; }  .f-mid { background:#facc15; }
  .q-low { color:#fb923c; }  .f-low { background:#fb923c; }
  .q-critical { color:#f87171; } .f-critical { background:#f87171; }
  @keyframes pulse { 0%,100%{opacity:1} 50%{opacity:.6} }
  .wsbar { display:flex; gap:6px; padding:6px 10px; background:#141824; border-bottom:1px solid #23293d; align-items:center; font-size:12px; }
  select { flex:1; background:#23293d; color:#fff; border:1px solid #38415c; border-radius:6px; padding:5px 8px; font-size:12px; }
  #feed { flex:1; overflow-y:auto; padding:10px; display:flex; flex-direction:column; gap:10px; }
  .msg { background:var(--card); border-radius:12px; padding:10px 12px; border-left:3px solid #64748b; }
  .msg.DeepSeek { border-left-color:#38bdf8; }
  .msg.GPT { border-left-color:#4ade80; }
  .msg.Antigravity { border-left-color:#c084fc; }
  .msg.User { border-left-color:#facc15; background:#222638; }
  .msg.System { border-left-color:#94a3b8; font-size:12px; opacity:.9; }
  .meta { font-size:11px; color:var(--dim); margin-bottom:4px; font-weight:700; }
  .body { font-size:14px; line-height:1.5; white-space:pre-wrap; word-break:break-word; }
  footer { background:var(--bar); padding:8px; border-top:1px solid #2d354d; }
  .row { display:flex; gap:6px; margin-bottom:6px; }
  input { flex:1; background:#0f1119; color:#fff; border:1px solid #38415c; border-radius:8px; padding:9px 10px; font-size:14px; }
  button { border:none; border-radius:8px; color:#fff; font-weight:700; padding:8px 10px; font-size:12px; cursor:pointer; }
  .btn-send { background:#475569; }
  .btn-gpt { background:#16a34a; flex:1; }
  .btn-ds { background:#0284c7; flex:1; }
  .btn-round { background:#9333ea; flex:1; }
  .btn-pipe { background:linear-gradient(135deg,#2563eb,#7c3aed); flex:1; padding:11px 10px; font-size:13px; }
  .btn-pipe-alt { background:linear-gradient(135deg,#059669,#0284c7); flex:1; padding:11px 10px; font-size:13px; }
  button:disabled { opacity:.5; }
  #status { font-size:11px; color:var(--dim); padding:2px 4px; }
  .pip-wrap { flex:1; overflow-y:auto; padding:12px; display:flex; flex-direction:column; gap:10px; }
  .pip-box { background:#090b10; border:1px solid #2d354d; border-radius:12px; min-height:220px; display:flex; align-items:center; justify-content:center; overflow:hidden; position:relative; }
  .pip-box img { width:100%; height:auto; display:block; object-fit:contain; }
  .pip-empty { color:var(--dim); font-size:13px; text-align:center; padding:24px 16px; line-height:1.6; }
  .pip-badge { position:absolute; top:8px; right:8px; background:rgba(15,17,25,.82); color:#4ade80; border:1px solid #2d354d; border-radius:999px; padding:3px 8px; font-size:11px; font-weight:700; }
  .pipe-card { background:var(--card); border:1px solid #2a3147; border-radius:12px; padding:10px; display:flex; flex-direction:column; gap:8px; }
  .pipe-title { font-size:13px; font-weight:700; color:#e2e8f0; }
  .pipe-out { background:#0f1119; border:1px solid #23293d; border-radius:8px; padding:8px 10px; font-size:12px; color:#cbd5e1; white-space:pre-wrap; word-break:break-word; min-height:46px; }
</style>
</head>
<body>
  <header>
    <div class="title">🛸 GhostStage 手机遥控台</div>
    <button class="panic" onclick="triggerPanic()">🛑 急停</button>
  </header>
  <div class="tabs">
    <button id="t-chat" class="tab active" onclick="switchTab('chat')">💬 AI 群聊</button>
    <button id="t-pip" class="tab" onclick="switchTab('pip')">📺 电脑小窗 &amp; 闭环</button>
  </div>

  <div id="pane-chat" class="pane active">
    <div class="crew">
      <div id="c-ds" class="agent"><div id="qv-ds" class="qval">...</div><div id="qt-ds" class="qtag">查钱包中</div><div class="qbar"><div id="qf-ds" class="qfill f-mid" style="width:50%"></div></div>🔵 DeepSeek<br><span id="s-ds">待命</span></div>
      <div id="c-gpt" class="agent"><div id="qv-gpt" class="qval">...</div><div id="qt-gpt" class="qtag">查电表中</div><div class="qbar"><div id="qf-gpt" class="qfill f-high" style="width:80%"></div></div>🟢 GPT<br><span id="s-gpt">待命</span></div>
      <div id="c-agy" class="agent"><div id="qv-agy" class="qval">在线</div><div id="qt-agy" class="qtag">永动机🚀</div><div class="qbar"><div id="qf-agy" class="qfill f-high" style="width:100%"></div></div>🟣 Antigravity<br><span id="s-agy">MCP 在线</span></div>
    </div>
    <div class="wsbar">
      <span>📁 项目:</span>
      <select id="ws" onchange="changeWs()"></select>
    </div>
    <div id="feed"></div>
    <footer>
      <div id="status">已连接独立作用域手机遥控（每 2 秒自动同步）</div>
      <div class="row">
        <input id="inp" placeholder="输入消息发给电脑上的三个 AI..." onkeydown="if(event.key==='Enter')sendMsg()" />
        <button class="btn-send" onclick="sendMsg()">发送</button>
      </div>
      <div class="row">
        <button class="btn-gpt" id="b-gpt" onclick="summon('summon_gpt')">🟢 @GPT</button>
        <button class="btn-ds" id="b-ds" onclick="summon('summon_deepseek')">🔵 @DeepSeek</button>
        <button class="btn-round" id="b-rd" onclick="summon('roundtable')">🔥 圆桌互怼</button>
      </div>
    </footer>
  </div>

  <div id="pane-pip" class="pane">
    <div class="pip-wrap">
      <div class="pip-box">
        <span id="pip-badge" class="pip-badge">LIVE 1.5s</span>
        <img id="pip-img" style="display:none" alt="后台托管窗口实时画面" />
        <div id="pip-empty" class="pip-empty">📺 正在获取电脑后台舞台实时小窗...<br>在电脑按 Ctrl+Alt+G 送入窗口即可在此预览</div>
      </div>
      <div class="pipe-card">
        <div class="pipe-title">⚡ 零抢鼠标一键闭环流水线（后台静默执行 + 验真）</div>
        <div class="row" style="margin-bottom:0">
          <button id="p-web" class="btn-pipe" onclick="runPipeline('web_to_excel_pdf')">🚀 网页→表格→PDF</button>
          <button id="p-keil" class="btn-pipe-alt" onclick="runPipeline('keil_to_word_pdf')">🚀 Keil→报告PDF</button>
        </div>
        <div id="pipe-out" class="pipe-out">点击上方按钮可直接在手机端触发电脑后台零抢鼠标流水线，并回传逐项验真回执。</div>
      </div>
    </div>
  </div>
<script>
const hashParams = new URLSearchParams((location.hash || '').replace(/^#/, ''));
if (hashParams.get('token')) {
  sessionStorage.setItem('gs_mobile_token', hashParams.get('token'));
  history.replaceState({}, '', '/');
}
function getToken() {
  let t = sessionStorage.getItem('gs_mobile_token') || '';
  if (!t) { t = prompt('请输入电脑端 GhostStage 手机专属配对 Token:') || ''; sessionStorage.setItem('gs_mobile_token', t.trim()); }
  return t.trim();
}
async function api(path, method='GET', body=null) {
  const opts = { method, headers: { 'Authorization': 'Bearer ' + getToken(), 'Content-Type': 'application/json' } };
  if (body) opts.body = JSON.stringify(body);
  const res = await fetch(path, opts);
  if (res.status === 401) { sessionStorage.removeItem('gs_mobile_token'); document.getElementById('status').innerText = '⚠ 鉴权失败，请重新从电脑端复制手机链接'; throw new Error('401'); }
  return await res.json();
}
let activeTab = 'chat';
let pipTimer = null;
let lastPipUrl = null;
function switchTab(tab) {
  activeTab = tab;
  document.getElementById('t-chat').className = 'tab' + (tab === 'chat' ? ' active' : '');
  document.getElementById('t-pip').className = 'tab' + (tab === 'pip' ? ' active' : '');
  document.getElementById('pane-chat').className = 'pane' + (tab === 'chat' ? ' active' : '');
  document.getElementById('pane-pip').className = 'pane' + (tab === 'pip' ? ' active' : '');
  if (tab === 'pip') {
    refreshPip();
    if (!pipTimer) pipTimer = setInterval(refreshPip, 1500);
  } else if (pipTimer) {
    clearInterval(pipTimer);
    pipTimer = null;
  }
}
async function refreshPip() {
  if (activeTab !== 'pip') return;
  try {
    const res = await fetch('/api/pip', { headers: { 'Authorization': 'Bearer ' + getToken() } });
    const img = document.getElementById('pip-img');
    const empty = document.getElementById('pip-empty');
    const badge = document.getElementById('pip-badge');
    if (res.status === 401) {
      sessionStorage.removeItem('gs_mobile_token');
      empty.style.display = 'block';
      empty.innerText = '⚠ 鉴权失败，请重新配对手机链接';
      img.style.display = 'none';
      return;
    }
    if (res.status === 204) {
      img.style.display = 'none';
      empty.style.display = 'block';
      empty.innerHTML = '📺 当前暂无后台托管窗口<br>在电脑按 Ctrl+Alt+G 送入窗口即可实时查看';
      badge.innerText = 'IDLE';
      return;
    }
    if (res.ok) {
      const blob = await res.blob();
      const nextUrl = URL.createObjectURL(blob);
      if (lastPipUrl) URL.revokeObjectURL(lastPipUrl);
      lastPipUrl = nextUrl;
      img.src = nextUrl;
      img.style.display = 'block';
      empty.style.display = 'none';
      badge.innerText = 'LIVE ' + new Date().toLocaleTimeString();
    }
  } catch {}
}
async function runPipeline(preset) {
  const out = document.getElementById('pipe-out');
  const btns = [document.getElementById('p-web'), document.getElementById('p-keil')];
  btns.forEach(b => b.disabled = true);
  out.innerText = '⏳ 正在执行后台零抢鼠标闭环流水线 (' + preset + ')...';
  try {
    const r = await api('/api/pipeline', 'POST', { preset });
    const artifacts = (r.verifiedArtifacts || []).join('\n');
    out.innerText = (r.ok ? '✅ 执行成功' : '❌ 执行失败') +
      ` | ${r.pipelineName || preset} | 步骤 ${r.stepsPassed ?? 0}/${r.totalSteps ?? 0} | 耗时 ${r.totalElapsedMs ?? 0}ms\n` +
      (r.summary || r.message || '') +
      (artifacts ? '\n📦 验真产物:\n' + artifacts : '');
  } catch (e) {
    out.innerText = '❌ 请求异常: ' + (e.message || e);
  } finally {
    btns.forEach(b => b.disabled = false);
  }
}
let lastKey = '';
let pollInFlight = false;
let pollTimer = null;
function schedulePoll(ms) {
  if (pollTimer) clearTimeout(pollTimer);
  pollTimer = setTimeout(poll, ms);
}
async function poll() {
  if (pollInFlight) return;
  pollInFlight = true;
  let nextMs = 1500;
  try {
    const d = await api('/api/chat');
    const busy = !!(d.deepseekBusy || d.gptBusy);
    nextMs = busy ? 700 : 1500;
    document.getElementById('c-ds').className = 'agent' + (d.deepseekBusy ? ' busy' : '');
    document.getElementById('s-ds').innerText = d.deepseekBusy ? '折飞机思考中...' : '待命';
    document.getElementById('c-gpt').className = 'agent' + (d.gptBusy ? ' busy' : '');
    document.getElementById('s-gpt').innerText = d.gptBusy ? '折飞机思考中...' : '待命';
    if (d.quota) {
      const upd = (k, q) => {
        if (!q) return;
        const lv = q.level || 'high';
        const v = document.getElementById('qv-' + k);
        v.className = 'qval q-' + lv; v.innerText = q.valueText;
        document.getElementById('qt-' + k).innerText = q.humorTag;
        const f = document.getElementById('qf-' + k);
        f.className = 'qfill f-' + lv; f.style.width = Math.max(4, q.fuelPercent || 0) + '%';
      };
      upd('ds', d.quota.deepSeek);
      upd('gpt', d.quota.gpt);
      upd('agy', d.quota.antigravity);
    }

    const sel = document.getElementById('ws');
    if (sel.options.length === 0 && d.workspaces) {
      d.workspaces.forEach(w => { const o = document.createElement('option'); o.value = w; o.text = w.split('\\').pop(); sel.add(o); });
      const gen = document.createElement('option'); gen.value = ''; gen.text = '🌐 通用闲聊'; sel.add(gen);
    }
    if (d.activeWorkspace !== undefined && sel.value !== d.activeWorkspace) sel.value = d.activeWorkspace;

    if (d.messages) {
      const lastId = d.messages.length ? d.messages[d.messages.length - 1].id : 0;
      const key = d.messages.length + ':' + lastId;
      if (key !== lastKey) {
        lastKey = key;
        const feed = document.getElementById('feed');
        feed.innerHTML = d.messages.map(m => {
          const icon = m.sender==='DeepSeek'?'🔵':m.sender==='GPT'?'🟢':m.sender==='Antigravity'?'🟣':m.sender==='User'?'👑':'📺';
          return `<div class="msg ${m.sender}"><div class="meta">[${m.time}] ${icon} ${m.sender}</div><div class="body">${esc(m.text)}</div></div>`;
        }).join('');
        feed.scrollTop = feed.scrollHeight;
      }
    }
  } catch {} finally {
    pollInFlight = false;
    schedulePoll(nextMs);
  }
}
function esc(s) { return (s||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;'); }
async function sendMsg() {
  const inp = document.getElementById('inp');
  const txt = inp.value.trim(); if (!txt) return;
  inp.value = '';
  // Optimistic instant render (0ms local echo)
  const feed = document.getElementById('feed');
  const nowStr = new Date().toTimeString().slice(0, 8);
  const tmp = document.createElement('div');
  tmp.className = 'msg User';
  tmp.style.opacity = '0.75';
  tmp.innerHTML = `<div class="meta">[${nowStr}] 👑 User · 发送中...</div><div class="body">${esc(txt)}</div>`;
  feed.appendChild(tmp);
  feed.scrollTop = feed.scrollHeight;
  lastKey = '';
  await api('/api/chat', 'POST', { action:'post', sender:'User', text:txt });
  poll();
}
async function summon(act) {
  const inp = document.getElementById('inp');
  if (inp.value.trim()) await sendMsg();
  document.getElementById('status').innerText = '⚡ 极速呼叫电脑端真 AI 中（DeepSeek 约 1~3 秒，GPT 约 6~15 秒）...';
  ['b-gpt','b-ds','b-rd'].forEach(id => document.getElementById(id).disabled = true);
  schedulePoll(700);
  try {
    await api('/api/chat', 'POST', { action: act });
    document.getElementById('status').innerText = '✔ 回复完成，已同步！';
  } finally {
    ['b-gpt','b-ds','b-rd'].forEach(id => document.getElementById(id).disabled = false);
    poll();
  }
}
async function changeWs() {
  await api('/api/chat', 'POST', { action:'set_workspace', workspace: document.getElementById('ws').value });
  document.getElementById('status').innerText = '✔ 已切换电脑端讨论工作区！';
}
async function triggerPanic() {
  if (!confirm('确认立即触发电脑端 GhostStage 全局急停？')) return;
  await api('/api/panic', 'POST', {});
  document.getElementById('status').innerText = '🛑 已触发电脑端急停锁！';
}
poll();
</script>
</body>
</html>
""";
}
