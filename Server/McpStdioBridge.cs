using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GhostStage.Core;

namespace GhostStage.Server;

/// <summary>
/// Standard MCP stdio bridge (--mcp-stdio).
/// Lets Antigravity, Cursor, Claude Desktop, deepseek-harness, etc. connect via standard MCP stdio.
/// Automatically launches the GhostStage tray daemon if it is not already running and attaches the local Bearer token.
/// </summary>
internal static class McpStdioBridge
{
    public static async Task RunAsync(int port, string? assignmentId = null)
    {
        string baseUrl = $"http://127.0.0.1:{port}";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        if (assignmentId is null) await EnsureDaemonRunningAsync(http, baseUrl, port);

        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (true)
        {
            string? line = await stdin.ReadLineAsync();
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            // MCP notifications have no "id" and must not receive a JSON-RPC response
            bool isNotification = false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("id", out _))
                    isNotification = true;
            }
            catch
            {
                continue;
            }

            if (isNotification) continue;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp")
                {
                    Content = new StringContent(line, Encoding.UTF8, "application/json")
                };
                string? token = LocalAuthToken.ReadTokenFromDisk();
                if (!string.IsNullOrEmpty(token))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (!string.IsNullOrEmpty(assignmentId))
                    req.Headers.Add("X-GhostStage-Assignment", assignmentId);
                using var resp = await http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    await stdout.WriteLineAsync(body);
                }
            }
            catch (Exception ex)
            {
                string err = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (object?)null,
                    error = new { code = -32000, message = $"GhostStage bridge error: {ex.Message}" }
                });
                await stdout.WriteLineAsync(err);
            }
        }
    }

    private static async Task EnsureDaemonRunningAsync(HttpClient http, string baseUrl, int port)
    {
        if (await IsHealthyAsync(http, baseUrl)) return;

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--port {port}",
                    UseShellExecute = false
                });
            }
            catch { }
        }

        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(250);
            if (await IsHealthyAsync(http, baseUrl)) return;
        }
    }

    private static async Task<bool> IsHealthyAsync(HttpClient http, string baseUrl)
    {
        try
        {
            using var resp = await http.GetAsync($"{baseUrl}/health");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
