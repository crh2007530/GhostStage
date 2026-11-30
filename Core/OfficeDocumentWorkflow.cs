using System.Text;
using System.Text.Json;

namespace GhostStage.Core;

internal static class OfficeDocumentWorkflow
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage", "workflows", "office");
    private static readonly Dictionary<string, string> Extensions = new(StringComparer.Ordinal)
    {
        ["excel"] = ".xlsx",
        ["word"] = ".docx",
        ["powerpoint"] = ".pptx"
    };

    public static async Task<(bool Ok, object Result)> RunAsync(JsonElement request, CancellationToken token)
    {
        if (!await Gate.WaitAsync(0, token))
            return (false, new { ok = false, message = "Another Office verification is running." });

        string? temporary = null;
        string? stagedRecipe = null;
        try
        {
            string action = Read(request, "action");
            if (action is not ("run_and_save" or "replay"))
                throw new InvalidOperationException("Choose run_and_save or replay.");

            string name = Read(request, "name");
            string recipe = FileAutomation.WorkflowPath(Store, name);
            string app = Read(request, "app");
            if (action == "replay")
            {
                using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(recipe, token));
                app = Read(saved.RootElement, "app");
            }
            else if (File.Exists(recipe))
                throw new IOException("The workflow name already exists. Use replay or choose a new name.");

            string output = FileAutomation.LocalPath(Read(request, "output"));
            string directory = Path.GetDirectoryName(output)!;
            if (!Extensions.TryGetValue(app, out string? extension) ||
                !Path.GetExtension(output).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(output) || !Directory.Exists(directory))
                throw new InvalidOperationException("Specify Excel (.xlsx), Word (.docx) or PowerPoint (.pptx) and an unused output in an existing directory.");

            string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            string worker = Path.Combine(AppContext.BaseDirectory, "adapters", "windows-apps", "verify-office-document.ps1");
            temporary = Path.Combine(directory, $"GhostStage-{Guid.NewGuid():N}{extension}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            string stdout = await NativeRecipe.RunTool(shell, directory, timeout.Token,
                "-NoProfile", "-NonInteractive", "-STA", "-File", worker, "-App", app, "-Output", temporary);
            using var response = JsonDocument.Parse(stdout);
            var report = response.RootElement;
            if (Read(report, "app") != app || Read(report, "file") != temporary ||
                !report.GetProperty("reopened").GetBoolean() || new FileInfo(temporary).Length == 0)
                throw new IOException("Office did not confirm an actual reopen.");

            if (action == "run_and_save")
            {
                Directory.CreateDirectory(Store);
                stagedRecipe = recipe + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(stagedRecipe, JsonSerializer.Serialize(new { app }), Encoding.UTF8, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: false);
            temporary = null;
            if (stagedRecipe is not null)
            {
                try { File.Move(stagedRecipe, recipe, overwrite: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return (false, new { ok = false, output, reopened = true, saved = false, message = error.Message });
                }
            }
            return (true, new { ok = true, action, name, app, output, version = Read(report, "officeVersion"),
                reopened = true, screenshots = 0, evidence = report.GetProperty("values").Clone() });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (false, new { ok = false, message = "The Office background verification timed out." });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException)
        {
            return (false, new { ok = false, message = error.Message });
        }
        finally
        {
            DeletePending(temporary);
            DeletePending(stagedRecipe);
            Gate.Release();
        }
    }

    private static string Read(JsonElement input, string field) => input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static void DeletePending(string? pending)
    {
        if (pending is null) return;
        try { File.Delete(pending); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
