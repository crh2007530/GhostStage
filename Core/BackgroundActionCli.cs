using System.Text.Json;
using GhostStage.Native;

namespace GhostStage.Core;

// One-shot background operations, without starting a second window manager.
internal static class BackgroundActionCli
{
    public static int Run(string[] args)
    {
        if (args.Length != 3 || !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2])) return 2;
        try
        {
            using var request = JsonDocument.Parse(File.ReadAllText(args[1]));
            var root = request.RootElement;
            var hwnd = new IntPtr(root.GetProperty("hwnd").GetInt64());
            if (!Win32.IsWindow(hwnd)) throw new ArgumentException("Invalid window handle.");
            string? name = root.TryGetProperty("nameContains", out var n) ? n.GetString() : null;
            string? id = root.TryGetProperty("automationId", out var a) ? a.GetString() : null;
            // Reserve the evidence file before performing any action; never overwrite.
            using var output = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            object result;
            bool ok;
            switch (root.GetProperty("action").GetString())
            {
                case "inspect":
                    var nodes = BackgroundInteractor.InspectTree(hwnd, 24, 1000);
                    ok = nodes.Count > 0;
                    result = new { ok, nodes };
                    break;
                case "click":
                    if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id))
                        throw new ArgumentException("A semantic selector is required; no blind coordinate fallback.");
                    var clicked = BackgroundInteractor.ClickElement(hwnd, name, id);
                    ok = clicked.Ok;
                    result = clicked;
                    break;
                default: throw new ArgumentException("Supported actions: inspect, click.");
            }
            JsonSerializer.Serialize(output, result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            return ok ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return 2;
        }
    }
}
