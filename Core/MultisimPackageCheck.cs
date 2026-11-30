using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using GhostStage.Native;

namespace GhostStage.Core;

internal static class MultisimPackageCheck
{
    [DllImport("user32.dll")]
    private static extern bool GetPhysicalCursorPos(out Win32.POINT point);

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathFullyQualified(args[1]) || Directory.Exists(args[1]) || File.Exists(args[1])) return 2;
        string root = args[1];
        Directory.CreateDirectory(root);
        string recipes = Path.Combine(root, "recipes");
        const string name = "divider-acceptance";
        using var stage = new StageManager();
        var start = ReadInput();
        bool sameForeground = start.Foreground != IntPtr.Zero, sameCursor = start.Cursor.HasValue;
        int samples = 0;
        using var done = new CancellationTokenSource();
        var monitor = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                var sample = ReadInput();
                sameForeground &= start.Foreground == sample.Foreground;
                sameCursor &= start.Cursor == sample.Cursor;
                samples++;
                await Task.Delay(20);
            }
        });
        var results = new List<JsonElement>();
        bool accepted = true;
        try
        {
            foreach (string action in new[] { "run_project_and_save", "replay_project" })
            {
                var request = JsonSerializer.SerializeToElement(new { action, name, outputRoot = root });
                var (ok, result) = await MultisimWorkflow.RunAsync(stage, request, CancellationToken.None, recipes);
                var entry = JsonSerializer.SerializeToElement(result);
                results.Add(entry);
                accepted &= ok && Verify(entry);
                if (!accepted) break;
            }
        }
        finally
        {
            done.Cancel();
            await monitor;
        }
        accepted &= results.Count == 2 && samples > 0 && sameForeground && sameCursor &&
            results[0].GetProperty("output").GetString() != results[1].GetProperty("output").GetString();
        using var package = File.OpenRead(Environment.ProcessPath!);
        using var file = new FileStream(Path.Combine(root, "acceptance.json"), FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(file, new
        {
            accepted, samples, sameForeground, sameCursor, screenshots = 0,
            windowsVersion = Environment.OSVersion.Version.ToString(),
            executableSha256 = Convert.ToHexString(SHA256.HashData(package)),
            runs = results
        }, new JsonSerializerOptions { WriteIndented = true });
        return accepted ? 0 : 1;
    }

    private static bool Verify(JsonElement result)
    {
        var evidence = result.GetProperty("verification");
        string output = result.GetProperty("output").GetString()!;
        return evidence.GetProperty("reopened").GetBoolean() &&
            evidence.GetProperty("wireCount").GetInt32() == 3 &&
            evidence.GetProperty("componentCount").GetInt32() == 4 &&
            evidence.GetProperty("inputVolts").GetDouble() == 5.0 &&
            evidence.GetProperty("outputVolts").GetDouble() == 2.5 &&
            File.Exists(Path.Combine(output, "divider.ms14")) &&
            File.Exists(Path.Combine(output, "native-connections.csv")) &&
            File.Exists(Path.Combine(output, "simulation.log")) &&
            File.Exists(result.GetProperty("recipe").GetString());
    }

    private static (IntPtr Foreground, (int X, int Y)? Cursor) ReadInput() =>
        (Win32.GetForegroundWindow(), GetPhysicalCursorPos(out var point) ? (point.X, point.Y) : null);
}
