using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace GhostStage.Core;

internal static class ProteusReplay
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<(bool Ok, object Result)> RunAsync(StageManager stage, bool rebuild, CancellationToken cancellation)
    {
        if (!Gate.Wait(0))
            return (false, new { ok = false, message = "A Proteus replay is already running." });
        string? stopPath = null;
        string? output = null;
        try
        {
            string adapter = Path.Combine(AppContext.BaseDirectory, "adapters", "proteus-rc");
            string[] required = ["worker.py", "recipe.json", "Blank.pdsprj", "rc-private-cursor32.dll", "rc-private-launch.exe"];
            if (required.Any(name => !File.Exists(Path.Combine(adapter, name))))
                return (false, new { ok = false, message = "The isolated Proteus adapter is missing from this build." });
            string? executable = CrewChatBus.FindProteusExecutable();
            if (executable is null || FileVersionInfo.GetVersionInfo(executable).FileVersion != "8.17.37159")
                return (false, new { ok = false, message = "This drawing replay was qualified on Proteus 8.17.37159." });

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            output = Path.Combine(desktop, $"Proteus RC 后台重跑 {DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
            string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostStage", "workflows");
            Directory.CreateDirectory(store);
            string packagedRecipe = Path.Combine(adapter, "recipe.json");
            string savedRecipe = Path.Combine(store, "proteus-rc.json");
            string savedSchematic = Path.Combine(store, "proteus-rc.pdsprj");
            byte[] approvedRecipe = File.ReadAllBytes(packagedRecipe);
            bool replayingSaved = File.Exists(savedRecipe) && File.ReadAllBytes(savedRecipe).AsSpan().SequenceEqual(approvedRecipe);
            bool useCache = !rebuild && replayingSaved && File.Exists(savedSchematic);
            stopPath = Path.Combine(store, $"{Guid.NewGuid():N}.cancel");

            var start = new ProcessStartInfo
            {
                FileName = "python.exe", UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = adapter,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in new[] { Path.Combine(adapter, "worker.py"), "--proteus", executable,
                         "--output", output, "--recipe", replayingSaved ? savedRecipe : packagedRecipe, "--cancel", stopPath })
                start.ArgumentList.Add(arg);
            if (useCache)
            {
                start.ArgumentList.Add("--cached");
                start.ArgumentList.Add(savedSchematic);
            }
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            if (stage.PanicLocked || cancellation.IsCancellationRequested)
                return (false, new { ok = false, message = "GhostStage stopped before starting the Proteus worker." });
            using var process = Process.Start(start);
            if (process is null)
                return (false, new { ok = false, message = "Could not start the Proteus worker." });
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var exited = process.WaitForExitAsync();
            var timer = Stopwatch.StartNew();
            while (!exited.IsCompleted)
            {
                if ((stage.PanicLocked || cancellation.IsCancellationRequested || timer.Elapsed > TimeSpan.FromMinutes(4))
                    && !File.Exists(stopPath))
                    File.WriteAllText(stopPath, "");
                await Task.WhenAny(exited, Task.Delay(200));
            }
            await exited;
            string trace = await stdout;
            string error = await stderr;
            string receiptPath = Path.Combine(output, "验收.json");
            if (process.ExitCode != 0 || !File.Exists(receiptPath))
                return (false, new { ok = false, output, trace, message = error.Trim() });
            using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
            if (!useCache)
            {
                SaveAtomically(savedSchematic, File.ReadAllBytes(Path.Combine(output, "verified-schematic.pdsprj")));
                SaveAtomically(savedRecipe, approvedRecipe);
            }
            return (true, new { ok = true, output, recipe = savedRecipe, replayingSaved, receipt = receipt.RootElement.Clone() });
        }
        catch (Exception ex)
        {
            return (false, new { ok = false, output, message = ex.Message });
        }
        finally
        {
            try
            {
                if (stopPath is not null) File.Delete(stopPath);
            }
            finally { Gate.Release(); }
        }
    }

    private static void SaveAtomically(string path, byte[] data)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, data);
        File.Move(temp, path, overwrite: true);
    }
}
