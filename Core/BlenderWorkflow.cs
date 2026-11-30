using System.Diagnostics;
using System.Text.Json;

namespace GhostStage.Core;

internal static class BlenderWorkflow
{
    public static async Task<(bool Ok, object Result)> RunAsync(JsonElement args, CancellationToken token)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String || action.GetString() != "verify_scene")
            return Failure("unsupported_action");

        try
        {
            if (!args.TryGetProperty("executable", out var path) || path.ValueKind != JsonValueKind.String ||
                !Path.IsPathFullyQualified(path.GetString()!) || !args.TryGetProperty("output", out var target) ||
                target.ValueKind != JsonValueKind.String || !Path.IsPathFullyQualified(target.GetString()!))
                return Failure("absolute_executable_and_output_required");
            string executable = Path.GetFullPath(path.GetString()!);
            string output = Path.GetFullPath(target.GetString()!);
            if (!File.Exists(executable) || !Path.GetFileName(executable).Equals("blender.exe", StringComparison.OrdinalIgnoreCase))
                return Failure("blender_executable_missing");
            var version = FileVersionInfo.GetVersionInfo(executable);
            if (version.ProductName?.Contains("Blender", StringComparison.OrdinalIgnoreCase) != true)
                return Failure("blender_version_metadata_missing");
            if (!Path.GetExtension(output).Equals(".blend", StringComparison.OrdinalIgnoreCase) || File.Exists(output) ||
                !Directory.Exists(Path.GetDirectoryName(output))) return Failure("new_blend_output_required");

            string script = Path.Combine(AppContext.BaseDirectory, "adapters", "blender", "verify_scene.py");
            if (!File.Exists(script)) return Failure("bundled_blender_recipe_missing");
            var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "--background", "--factory-startup", "--disable-autoexec",
                "--python-exit-code", "23", "--python", script, "--", output }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return Failure("blender_start_failed");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                token.ThrowIfCancellationRequested();
                return Failure("blender_workflow_timed_out");
            }
            string outputText = await stdout;
            string errorText = await stderr;
            string? evidence = outputText.Split('\n').Select(line => line.Trim())
                .LastOrDefault(line => line.StartsWith('{') && line.EndsWith('}'));
            if (process.ExitCode == 0 && evidence is not null && File.Exists(output))
                return (true, new { ok = true, recipe = "verify_scene", verification = JsonSerializer.Deserialize<JsonElement>(evidence) });
            string diagnostic = string.IsNullOrWhiteSpace(errorText) ? outputText : errorText;
            return (false, new { ok = false, reason = "blender_verification_failed", process.ExitCode, diagnostic = diagnostic[^Math.Min(2000, diagnostic.Length)..] });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or ArgumentException or JsonException)
        {
            return (false, new { ok = false, reason = "blender_workflow_error", message = ex.Message });
        }
    }

    private static (bool Ok, object Result) Failure(string reason) => (false, new { ok = false, reason });
}
