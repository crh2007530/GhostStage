using GhostStage.Core;
using GhostStage.UI;

namespace GhostStage;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        int port = 18923;
        bool showPip = true;
        bool mcpStdio = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int p))
                port = p;
            if (args[i] == "--no-pip")
                showPip = false;
            if (args[i] == "--mcp-stdio")
                mcpStdio = true;
        }

        if (mcpStdio)
        {
            GhostStage.Server.McpStdioBridge.RunAsync(port).GetAwaiter().GetResult();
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
}
