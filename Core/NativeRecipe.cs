using System.Diagnostics;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace GhostStage.Core;

internal static class NativeRecipe
{
    private const string Payload = "GhostStage native workflow\n";
    private sealed record Tool(string FileName, string? Product, string? Description);
    private static readonly IReadOnlyDictionary<string, Tool> Tools = new Dictionary<string, Tool>(StringComparer.Ordinal)
    {
        ["git"] = new("git.exe", "Git", "Git for Windows"),
        ["node"] = new("node.exe", "Node.js", null),
        ["python"] = new("python.exe", "Python", null),
        ["gowin_synthesis"] = new("gw_sh.exe", null, null),
        ["seven_zip"] = new("7z.exe", "7-Zip", "7-Zip Console"),
        ["ffmpeg_audio"] = new("ffmpeg.exe", null, null),
        ["windows_tar"] = new("tar.exe", "Windows", "bsdtar")
    };

    public static IReadOnlyCollection<string> Recipes => Tools.Keys.ToArray();

    public static async Task<(bool Ok, object Result)> RunAsync(JsonElement args, CancellationToken token)
    {
        try
        {
            string recipe = ReadString(args, "recipe");
            string executable = ReadString(args, "executable");
            string output = ReadString(args, "outputRoot");
            if (!Tools.TryGetValue(recipe, out var tool)) return Failure("unknown_recipe");
            if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(output) || !Directory.Exists(output))
                return Failure("absolute_executable_and_existing_output_root_required");
            executable = Path.GetFullPath(executable);
            if (!File.Exists(executable) || !Path.GetFileName(executable).Equals(tool.FileName, StringComparison.OrdinalIgnoreCase))
                return Failure("executable_not_found");
            var version = FileVersionInfo.GetVersionInfo(executable);
            if ((tool.Product is not null && version.ProductName?.Contains(tool.Product, StringComparison.OrdinalIgnoreCase) != true) ||
                (tool.Description is not null && version.FileDescription?.Contains(tool.Description, StringComparison.OrdinalIgnoreCase) != true) ||
                (recipe == "gowin_synthesis" && !File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "GowinSynthesis.exe"))))
                return Failure("unexpected_executable_metadata");
            if (recipe == "python" && version.FileMajorPart == 3 &&
                !File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, $"python3{version.FileMinorPart}.dll")))
                return Failure("python_runtime_dll_missing");

            string directory = Path.Combine(Path.GetFullPath(output), $"{recipe}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            if (recipe is not ("gowin_synthesis" or "ffmpeg_audio"))
                await File.WriteAllTextAsync(Path.Combine(directory, "source.txt"), Payload, new UTF8Encoding(false), token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            object evidence;
            switch (recipe)
            {
                case "git":
                    await RunTool(executable, directory, ct, "init", "--quiet", "--template=");
                    string objectId = (await RunTool(executable, directory, ct, "hash-object", "-w", "source.txt")).Trim();
                    if (objectId.Length is not (40 or 64) || !objectId.All(Uri.IsHexDigit) ||
                        await RunTool(executable, directory, ct, "cat-file", "blob", objectId) != Payload)
                        return Failure("git_readback_failed");
                    evidence = new { objectId, readbackBytes = Encoding.UTF8.GetByteCount(Payload) };
                    break;
                case "windows_tar":
                    await RunTool(executable, directory, ct, "-czf", "archive.tar.gz", "source.txt");
                    if ((await RunTool(executable, directory, ct, "-tzf", "archive.tar.gz")).TrimEnd() != "source.txt" ||
                        await RunTool(executable, directory, ct, "-xOzf", "archive.tar.gz", "source.txt") != Payload)
                        return Failure("archive_readback_failed");
                    evidence = new { archive = "archive.tar.gz", entry = "source.txt" };
                    break;
                case "seven_zip":
                    await RunTool(executable, directory, ct, "a", "-y", "-t7z", "archive.7z", "source.txt");
                    await RunTool(executable, directory, ct, "t", "archive.7z");
                    if (await RunTool(executable, directory, ct, "x", "-so", "-bsp0", "archive.7z", "source.txt") != Payload)
                        return Failure("seven_zip_readback_failed");
                    evidence = new { archive = "archive.7z", entry = "source.txt", readbackBytes = Encoding.UTF8.GetByteCount(Payload) };
                    break;
                case "ffmpeg_audio":
                    if (!(await RunTool(executable, directory, ct, "-version")).StartsWith("ffmpeg version ", StringComparison.OrdinalIgnoreCase))
                        return Failure("unexpected_ffmpeg_version_output");
                    await RunTool(executable, directory, ct, "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                        "sine=frequency=440:sample_rate=8000:duration=1", "-c:a", "pcm_s16le", "source.wav");
                    await RunTool(executable, directory, ct, "-nostdin", "-v", "error", "-ss", "0.250", "-i", "source.wav", "-t", "0.250",
                        "-ar", "16000", "-ac", "1", "-f", "s16le", "trimmed.pcm");
                    byte[] samples = await File.ReadAllBytesAsync(Path.Combine(directory, "trimmed.pcm"), ct);
                    int crossings = 0;
                    bool positive = false;
                    for (int i = 0; i + 1 < samples.Length; i += 2)
                    {
                        bool now = BinaryPrimitives.ReadInt16LittleEndian(samples.AsSpan(i, 2)) >= 0;
                        if (i > 0 && now != positive) crossings++;
                        positive = now;
                    }
                    if (samples.Length != 8000 || crossings is < 215 or > 225)
                        return Failure("ffmpeg_audio_readback_failed");
                    evidence = new { sampleRate = 16000, channels = 1, sampleCount = samples.Length / 2, durationMilliseconds = 250, crossings };
                    break;
                case "gowin_synthesis":
                    await File.WriteAllTextAsync(Path.Combine(directory, "shift_register.v"), GowinVerilog, ct);
                    await File.WriteAllTextAsync(Path.Combine(directory, "flow.tcl"), GowinFlow, ct);
                    string log = await RunTool(executable, directory, ct, "flow.tcl");
                    await File.WriteAllTextAsync(Path.Combine(directory, "gowin.log"), log, ct);
                    const string netlist = "impl/gwsynthesis/project.vg";
                    const string report = "impl/gwsynthesis/project_syn.rpt.html";
                    if (!log.Contains("GowinSynthesis finish", StringComparison.Ordinal) || !File.Exists(Path.Combine(directory, report)))
                        return Failure("gowin_synthesis_unverified");
                    string gates = await File.ReadAllTextAsync(Path.Combine(directory, netlist), ct);
                    if (!gates.Contains("module shift_register", StringComparison.Ordinal) ||
                        !gates.Contains("GowinSynthesis", StringComparison.Ordinal) || !gates.Contains("DFF", StringComparison.Ordinal))
                        return Failure("gowin_netlist_readback_failed");
                    evidence = new { netlist, report, device = "GW1NR-LV9QN88PC6/I5" };
                    break;
                default:
                    var script = recipe == "node" ? "transform.mjs" : "transform.py";
                    await File.WriteAllTextAsync(Path.Combine(directory, script), recipe == "node" ? NodeScript : PythonScript, ct);
                    if (recipe == "node") await RunTool(executable, directory, ct, script);
                    else await RunTool(executable, directory, ct, "-I", "-S", "-B", script);
                    using (var outputJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "result.json"), ct)))
                    {
                        if (outputJson.RootElement.GetProperty("words").GetInt32() != 3 ||
                            outputJson.RootElement.GetProperty("text").GetString() != "GHOSTSTAGE NATIVE WORKFLOW")
                            return Failure("transformation_readback_failed");
                        evidence = outputJson.RootElement.Clone();
                    }
                    break;
            }
            return (true, new { ok = true, recipe, directory, version = version.FileVersion, evidence });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failure("native_recipe_timeout"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException)
        {
            return (false, new { ok = false, reason = "native_recipe_failed", message = ex.Message });
        }
    }

    private static string ReadString(JsonElement args, string key) => args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static (bool Ok, object Result) Failure(string reason) => (false, new { ok = false, reason });

    internal static async Task<string> RunTool(string executable, string directory, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo { FileName = executable, WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string key in start.Environment.Keys.ToArray())
        {
            if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) || key.Equals("TAR_OPTIONS", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        }
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start the app's command line.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        string error = await stderr;
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(executable)} exited with {process.ExitCode}. {error[..Math.Min(error.Length, 1000)]}");
        return await stdout;
    }

    private const string NodeScript = """
        import { readFileSync, writeFileSync } from 'node:fs';
        const source = readFileSync('source.txt', 'utf8').trim();
        writeFileSync('result.json', JSON.stringify({ words: source.split(/\s+/).length, text: source.toUpperCase() }), {flag: 'wx'});
        """;

    private const string PythonScript = """
        import json
        from pathlib import Path
        source = Path('source.txt').read_text(encoding='utf-8').strip()
        with Path('result.json').open('x', encoding='utf-8') as out:
            json.dump({'words': len(source.split()), 'text': source.upper()}, out)
        """;

    private const string GowinVerilog = """
        module shift_register(input clk, input reset, input data_in, output reg [3:0] state);
            always @(posedge clk) begin
                if (reset) state <= 4'b0000;
                else state <= {state[2:0], data_in};
            end
        endmodule
        """;

    private const string GowinFlow = """
        set_device -name GW1NR-9C GW1NR-LV9QN88PC6/I5
        add_file shift_register.v
        set_option -top_module shift_register
        run syn

        """;
}
