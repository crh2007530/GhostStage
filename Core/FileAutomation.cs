using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GhostStage.Core;

internal static class FileAutomation
{
    public static async Task<(bool Ok, object Result)> ExecuteAsync(JsonElement request, CancellationToken ct)
    {
        string? temporary = null;
        try
        {
            string action = GetString(request, "action") ?? "";
            string? name = GetString(request, "saveAs");
            var args = request;
            string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GhostStage", "workflows", "files");
            if (action == "replay")
            {
                string recipe = WorkflowPath(store, GetString(args, "name"));
                using var parsed = JsonDocument.Parse(await File.ReadAllTextAsync(recipe, ct));
                args = parsed.RootElement.Clone();
                action = GetString(args, "action") ?? "";
            }
            if (name is not null) _ = WorkflowPath(store, name);
            var sources = action == "zip_files"
                ? (request.TryGetProperty("inputs", out var overridden) ? overridden : args.GetProperty("inputs"))
                    .EnumerateArray().Select(x => LocalPath(x.GetString())).ToArray()
                : [LocalPath(GetString(request, "input") ?? GetString(args, "input"))];
            if (sources.Length is < 1 or > 100 || sources.Any(x => !File.Exists(x)))
                throw new InvalidOperationException("Provide 1–100 existing local input files.");
            string output = LocalPath(GetString(request, "output") ?? GetString(args, "output"));
            if (File.Exists(output)) throw new IOException("The output already exists.");
            if (!Directory.Exists(Path.GetDirectoryName(output)))
                throw new DirectoryNotFoundException("The output directory does not exist.");
            temporary = Path.Combine(Path.GetDirectoryName(output)!,
                $".ghoststage-{Guid.NewGuid():N}{Path.GetExtension(output)}");
            ct.ThrowIfCancellationRequested();
            object evidence = action switch
            {
                "zip_files" => await Task.Run(() => MakeZip(sources, output, temporary, ct), ct),
                "resize_image" => await Task.Run(() => Resize(sources[0], output, temporary, args.GetProperty("width").GetInt32()), ct),
                "video_to_mp4" => await ConvertVideoAsync(sources[0], output, temporary, ct),
                _ => throw new InvalidOperationException("Choose zip_files, resize_image, video_to_mp4 or replay.")
            };
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: false);
            temporary = null;
            if (name is not null)
            {
                Directory.CreateDirectory(store);
                string recipe = WorkflowPath(store, name);
                string pending = recipe + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(pending, args.GetRawText(), ct);
                File.Move(pending, recipe, overwrite: true);
            }
            return (true, new { ok = true, action, output, evidence, screenshots = 0, saved = name });
        }
        catch (Exception ex) { return (false, new { ok = false, message = ex.Message }); }
        finally
        {
            if (temporary is not null && File.Exists(temporary))
                try { File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static string? GetString(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) ? value.GetString() : null;

    internal static string LocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\")
            || path.Length < 3 || path[1] != ':' || path.IndexOf(':', 2) != -1)
            throw new InvalidOperationException("Provide an absolute drive path.");
        return Path.GetFullPath(path);
    }

    internal static string WorkflowPath(string store, string? name)
    {
        if (name is null || !Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,64}\z"))
            throw new InvalidOperationException("Workflow names use 1–64 letters, digits, underscores or hyphens.");
        return Path.Combine(store, name + ".json");
    }

    private static object MakeZip(string[] files, string output, string temporary, CancellationToken ct)
    {
        if (!Path.GetExtension(output).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ZIP output requires the .zip extension.");
        var names = files.Select(Path.GetFileName).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new InvalidOperationException("Input files in one ZIP need distinct names.");
        using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(files[i], names[i]!);
            }
        using var saved = ZipFile.OpenRead(temporary);
        for (int i = 0; i < files.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var original = File.OpenRead(files[i]);
            using var entry = saved.GetEntry(names[i]!)!.Open();
            if (!SHA256.HashData(original).AsSpan().SequenceEqual(SHA256.HashData(entry)))
                throw new IOException("ZIP entry readback did not match the input file.");
        }
        return new { verifiedEntries = names };
    }

    private static object Resize(string source, string output, string temporary, int width)
    {
        if (width is < 1 or > 8192) throw new InvalidOperationException("Width must be 1–8192 pixels.");
        ImageFormat format = Path.GetExtension(output).ToLowerInvariant() switch
        {
            ".png" => ImageFormat.Png,
            ".jpg" or ".jpeg" => ImageFormat.Jpeg,
            _ => throw new InvalidOperationException("Choose PNG or JPEG output.")
        };
        using var original = Image.FromFile(source);
        int height = checked((int)Math.Max(1, Math.Round((double)original.Height * width / original.Width)));
        if ((long)width * height > 32_000_000) throw new InvalidOperationException("The resized image is too large.");
        using var image = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(image))
        {
            if (format.Guid == ImageFormat.Jpeg.Guid) graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(original, 0, 0, width, height);
        }
        image.Save(temporary, format);
        using var readback = Image.FromFile(temporary);
        if (readback.Width != width || readback.Height != height) throw new IOException("Image bounds did not pass readback.");
        return new { width, height };
    }

    private static async Task<object> ConvertVideoAsync(string source, string output, string temporary, CancellationToken ct)
    {
        if (!Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Video output requires the .mp4 extension.");
        string ffmpeg = FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg was not found on PATH or in the FormatFactory installation.");
        await RunAsync(ffmpeg, ["-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe",
            "-i", source, "-map", "0:v:0", "-map", "0:a?",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", temporary], ct);
        await RunAsync(ffmpeg, ["-nostdin", "-v", "error", "-i", temporary, "-map", "0:v:0", "-frames:v", "1", "-f", "null", "-"], ct);
        return new { decodedFirstVideoFrame = true, bytes = new FileInfo(temporary).Length };
    }

    private static async Task RunAsync(string executable, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo { FileName = executable, CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the media engine.");
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } throw; }
        string error = await stderr;
        if (process.ExitCode != 0) throw new IOException(error.Trim()[..Math.Min(error.Trim().Length, 800)]);
    }

    private static string? FindFfmpeg()
    {
        foreach (string path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(path.Trim('"'))) continue;
            string candidate = Path.Combine(path.Trim('"'), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var drive in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed))
        {
            string candidate = Path.Combine(drive.RootDirectory.FullName, "FormatFactory", "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
