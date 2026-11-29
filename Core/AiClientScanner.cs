using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhostStage.Core;

internal sealed record DetectedAiClient(
    string Id,
    string DisplayName,
    bool Installed,
    bool Connected,
    string ConfigPath);

/// <summary>
/// Scans the user's Windows machine for popular AI clients (Antigravity, OpenAI Codex,
/// Cursor, Claude Desktop, DeepSeek Harness) and connects GhostStage in 1 click (with backup).
/// </summary>
internal static class AiClientScanner
{
    private static string ExePathForward =>
        (Environment.ProcessPath ?? @"E:\gemine output\GhostStage\dist\GhostStage.exe").Replace('\\', '/');

    private static string ExePathNative =>
        Environment.ProcessPath ?? @"E:\gemine output\GhostStage\dist\GhostStage.exe";

    public static List<DetectedAiClient> Scan()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        var clients = new List<DetectedAiClient>();

        // 1. Antigravity
        string agyDir = Path.Combine(home, ".gemini", "config");
        string agyCfg = Path.Combine(agyDir, "mcp_config.json");
        clients.Add(new("antigravity", "反重力 (Antigravity)",
            Directory.Exists(Path.Combine(home, ".gemini")),
            FileContains(agyCfg, "ghoststage"), agyCfg));

        // 2. OpenAI Codex
        string codexDir = Path.Combine(home, ".codex");
        string codexCfg = Path.Combine(codexDir, "config.toml");
        clients.Add(new("codex", "GPT (OpenAI Codex)",
            Directory.Exists(codexDir),
            FileContains(codexCfg, "mcp_servers.ghoststage"), codexCfg));

        // 3. DeepSeek Harness
        string dshDir = Directory.Exists(@"E:\deepseek harness") ? @"E:\deepseek harness" : Path.Combine(home, ".dsh");
        string dshSkill = Path.Combine(dshDir, "skills", "ghoststage", "SKILL.md");
        clients.Add(new("dsh", "DeepSeek Harness (DSH)",
            Directory.Exists(@"E:\deepseek harness") || Directory.Exists(Path.Combine(home, ".dsh")),
            File.Exists(dshSkill), dshSkill));

        // 4. Cursor
        string cursorDir = Path.Combine(home, ".cursor");
        string cursorCfg = Path.Combine(cursorDir, "mcp.json");
        clients.Add(new("cursor", "Cursor",
            Directory.Exists(cursorDir),
            FileContains(cursorCfg, "ghoststage"), cursorCfg));

        // 5. Claude Desktop
        string claudeDir = Path.Combine(appData, "Claude");
        string claudeCfg = Path.Combine(claudeDir, "claude_desktop_config.json");
        clients.Add(new("claude_desktop", "Claude Desktop",
            Directory.Exists(claudeDir),
            FileContains(claudeCfg, "ghoststage"), claudeCfg));

        return clients;
    }

    public static (bool ok, string message) ConnectClient(string clientId)
    {
        var target = Scan().FirstOrDefault(c => c.Id.Equals(clientId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return (false, $"Unknown AI client '{clientId}'.");
        if (!target.Installed) return (false, $"{target.DisplayName} 未安装。");
        if (target.Connected) return (true, $"{target.DisplayName} 已接入 GhostStage。");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target.ConfigPath)!);
            if (File.Exists(target.ConfigPath))
                File.Copy(target.ConfigPath, target.ConfigPath + ".backup-ghoststage", overwrite: true);

            if (target.Id == "codex")
            {
                string block = $"\r\n[mcp_servers.ghoststage]\r\ncommand = '{ExePathNative}'\r\nargs = [\"--mcp-stdio\"]\r\nstartup_timeout_sec = 30\r\n";
                File.AppendAllText(target.ConfigPath, block, Encoding.UTF8);
            }
            else if (target.Id == "dsh")
            {
                File.WriteAllText(target.ConfigPath,
                    "---\nname: ghoststage\ndescription: Zero-hijack Windows background automation via http://127.0.0.1:18923\n---\nUse POST http://127.0.0.1:18923/fast-act, /smart, /browser, /wps/excel, /solidworks, /reflex/start.\n",
                    Encoding.UTF8);
            }
            else
            {
                // Standard mcpServers JSON (Antigravity / Cursor / Claude Desktop)
                JsonObject root = File.Exists(target.ConfigPath)
                    ? (JsonNode.Parse(File.ReadAllText(target.ConfigPath)) as JsonObject ?? new JsonObject())
                    : new JsonObject();
                var servers = root["mcpServers"] as JsonObject ?? new JsonObject();
                servers["ghoststage"] = new JsonObject
                {
                    ["command"] = ExePathForward,
                    ["args"] = new JsonArray("--mcp-stdio")
                };
                root["mcpServers"] = servers;
                File.WriteAllText(target.ConfigPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            }

            ActivityLog.Record("AutoInject", target.Id, true, $"Connected {target.DisplayName}");
            return (true, $"已成功为 {target.DisplayName} 接入 GhostStage（重启该软件生效）。");
        }
        catch (Exception ex)
        {
            return (false, $"接入失败: {ex.Message}");
        }
    }

    private static bool FileContains(string path, string needle)
    {
        try { return File.Exists(path) && File.ReadAllText(path).Contains(needle, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
