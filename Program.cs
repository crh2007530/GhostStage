using GhostStage.Core;
using GhostStage.UI;
using System.Text.Json;

namespace GhostStage;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.FirstOrDefault() == "--background-action-json")
        {
            Environment.ExitCode = BackgroundActionCli.Run(args);
            return;
        }
        if (args.FirstOrDefault() == "--verify-multisim-package")
        {
            Environment.ExitCode = MultisimPackageCheck.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        if (args.FirstOrDefault() == "--inspect-multisim-divider")
        {
            Environment.ExitCode = InspectMultisimDivider(args);
            return;
        }
        if (args.FirstOrDefault() is "--scan-window-controls-json" or "--prepare-window-json")
        {
            Environment.ExitCode = WriteControlIndex(args);
            return;
        }
        int port = 18923;
        bool showPip = true;
        bool mcpStdio = false;
        string? assignmentId = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int p))
                port = p;
            if (args[i] == "--no-pip")
                showPip = false;
            if (args[i] == "--mcp-stdio")
                mcpStdio = true;
            if (args[i] == "--assignment-id" && i + 1 < args.Length)
                assignmentId = args[++i];
        }

        if (mcpStdio)
        {
            GhostStage.Server.McpStdioBridge.RunAsync(port, assignmentId).GetAwaiter().GetResult();
            return;
        }

        // Single-instance guard scoped per port so tests on custom ports don't collide with daily instance
        using var mutex = new Mutex(true, $@"Local\GhostStage_Port_{port}", out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();

        int recovered = RecoveryStore.RecoverOrphanedWindows();

        using var context = new TrayAppContext(port, showPip, recovered);
        Application.Run(context);
    }

    private static int InspectMultisimDivider(string[] args)
    {
        if (args.Length != 3 || !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2])) return 2;
        try
        {
            var evidence = MultisimDesign.ReadDivider(args[1]);
            using var file = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or InvalidDataException or System.Xml.XmlException)
        {
            return 1;
        }
    }

    private static int WriteControlIndex(string[] args)
    {
        bool prepare = args[0] == "--prepare-window-json";
        bool refresh = prepare && args.Length == 4 && args[3] == "--refresh";
        if ((prepare ? args.Length != 3 && !refresh : args.Length is not (4 or 6)) || !long.TryParse(args[1], out long hwnd) || hwnd <= 0 ||
            !Path.IsPathFullyQualified(args[2])) return 2;
        int depth = 24, nodes = 600;
        if (args.Length == 6 && (!int.TryParse(args[4], out depth) || !int.TryParse(args[5], out nodes))) return 2;
        try
        {
            var operation = prepare ? WindowCompatibility.PrepareAsync(new IntPtr(hwnd), refresh, null, CancellationToken.None)
                : WindowControlScan.ScanAsync(new IntPtr(hwnd), depth, nodes, CancellationToken.None, args[3]);
            var (ok, result) = operation.GetAwaiter().GetResult();
            using var file = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(file, result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return ok ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 1;
        }
    }
}
