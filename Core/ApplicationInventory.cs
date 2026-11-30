using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace GhostStage.Core;

internal static class ApplicationInventory
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";

    internal sealed record Entry(string Name, string Source, string? AppId, string? Path, string SuggestedTool, long? Hwnd = null,
        string? ExecutablePath = null, string? Launcher = null, string? Availability = null, string? Version = null);

    public static async Task<object> DiscoverAsync(StageManager stage, JsonElement args, CancellationToken ct)
    {
        string filter = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filter", out var term)
            ? term.GetString() ?? "" : "";
        var entries = new List<Entry>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(Uninstall);
            foreach (string key in uninstall?.GetSubKeyNames() ?? [])
            {
                using var item = uninstall!.OpenSubKey(key);
                if (item?.GetValue("DisplayName") is string name && item.GetValue("SystemComponent") is not 1)
                    entries.Add(new(name, "installed", null, item.GetValue("InstallLocation") as string, Tool(name),
                        ExecutablePath: DisplayExecutable(item.GetValue("DisplayIcon") as string)));
            }

            using var paths = root.OpenSubKey(AppPaths);
            foreach (string key in paths?.GetSubKeyNames() ?? [])
            {
                using var item = paths!.OpenSubKey(key);
                if (item?.GetValue(null) is string path)
                    entries.Add(new(key, "app-path", null, path.Trim('"'), Tool(key)));
            }
        }
        int startCount = await AddStartAppsAsync(entries, ct);
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
        {
            string path = Environment.GetFolderPath(folder);
            if (!Directory.Exists(path)) continue;
            try
            {
                foreach (string shortcut in Directory.EnumerateFiles(path, "*.lnk"))
                {
                    string name = Path.GetFileNameWithoutExtension(shortcut);
                    entries.Add(new(name, "desktop-shortcut", null, shortcut, Tool(name)));
                }
            }
            catch (UnauthorizedAccessException) { }
        }
        var openWindows = stage.ListDesktopWindows();
        foreach (var window in openWindows)
            entries.Add(new(window.ProcessName, "open-window", null, null, Tool(window.ProcessName), window.Hwnd));

        bool resolveLaunchers = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("resolveLaunchers", out var resolve)
            && resolve.ValueKind == JsonValueKind.True;
        string launcherDiscovery = resolveLaunchers ? await AddResolvedLaunchersAsync(entries, ct) : "skipped";

        bool scanPortable = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("scanPortable", out var scan)
            && scan.ValueKind == JsonValueKind.True;
        bool portableScanTruncated = scanPortable && await Task.Run(() => AddPortableApps(entries, ct), ct);
        bool probeOpen = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("probeOpenWindows", out var probe)
            && probe.ValueKind == JsonValueKind.True;
        var capabilities = new List<object>();
        if (probeOpen)
        {
            foreach (var window in openWindows.Take(24))
            {
                if (filter.Length > 0 && !window.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                if (window.ProcessName.Contains("valorant", StringComparison.OrdinalIgnoreCase) ||
                    window.ProcessName.Contains("riot", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var nodes = await Task.Run(() => BackgroundInteractor.InspectTree(new IntPtr(window.Hwnd),
                            maxDepth: 4, maxNodes: 80, includeValues: false), ct)
                        .WaitAsync(TimeSpan.FromSeconds(2), ct);
                    var patterns = nodes.Where(node => node.IsEnabled).SelectMany(node => node.Patterns).Distinct().Order().ToArray();
                    capabilities.Add(new { name = window.ProcessName, hwnd = window.Hwnd,
                        status = patterns.Length == 0 ? "no_actionable_controls_seen" : "patterns_observed", patterns });
                }
                catch (TimeoutException)
                {
                    capabilities.Add(new { name = window.ProcessName, hwnd = window.Hwnd, status = "provider_timeout" });
                    break;
                }
            }
        }

        var matches = entries
            .Where(x => filter.Length == 0 || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (x.AppId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .DistinctBy(x => (x.Source, x.Name.ToUpperInvariant(), x.AppId, x.Path, x.Hwnd, x.Launcher))
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return new
        {
            ok = true, startMenuEntries = startCount, launcherDiscovery, portableScanTruncated, matches, capabilities,
            discoveryScope = "Installed registrations, App Paths, Start menu apps, Desktop shortcuts and visible processes. Optional bounded portable scan inspects executable metadata without launching apps.",
            compatibility = "Suggested tools are routing hints. A task must still be verified."
        };
    }

    private static string? DisplayExecutable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string location = Environment.ExpandEnvironmentVariables(value.Trim());
        int end = location.LastIndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return null;
        string path = location[..(end + 4)].Trim('"');
        return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    private static async Task<string> AddResolvedLaunchersAsync(List<Entry> entries, CancellationToken cancellation)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "adapters", "windows-apps", "resolve-installed-apps.ps1");
        if (!File.Exists(helper)) return "launcher_helper_missing";
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-File", helper }) start.ArgumentList.Add(argument);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using var process = Process.Start(start);
            if (process is null) return "launcher_helper_start_failed";
            try
            {
                string payload = await process.StandardOutput.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                if (process.ExitCode != 0) return "launcher_helper_failed";
                using var document = JsonDocument.Parse(payload);
                foreach (string group in new[] { "packaged", "shortcuts" })
                foreach (var item in document.RootElement.GetProperty(group).EnumerateArray())
                {
                    string name = Read("name") ?? "";
                    string source = Read("source") ?? "";
                    if (name.Length > 0 && source.Length > 0)
                        entries.Add(new(name, source, Read("appId"), Read("path"), Tool(name),
                            Launcher: Read("launcher"), Availability: Read("availability"), Version: Read("version")));

                    string? Read(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                }
                return "resolved";
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                cancellation.ThrowIfCancellationRequested();
                return "launcher_helper_timeout";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or JsonException or KeyNotFoundException)
        {
            return "launcher_helper_failed";
        }
    }

    private static bool AddPortableApps(List<Entry> entries, CancellationToken ct)
    {
        string localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        var roots = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady
            && !d.RootDirectory.FullName.Equals(systemRoot, StringComparison.OrdinalIgnoreCase))
            .Select(d => d.RootDirectory.FullName).Append(localPrograms);
        var directories = new Queue<(string Path, int Depth)>(roots.Where(Directory.Exists).Select(path => (path, 0)));
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var timer = Stopwatch.StartNew();
        int scanned = 0, visited = 0;
        while (directories.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (++visited > 2500 || timer.Elapsed > TimeSpan.FromSeconds(15)) return true;
            var (path, depth) = directories.Dequeue();
            try
            {
                foreach (string file in Directory.EnumerateFiles(path, "*.exe", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++scanned > 4000 || timer.Elapsed > TimeSpan.FromSeconds(15)) return true;
                    string basename = Path.GetFileNameWithoutExtension(file);
                    if (basename.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                        basename.StartsWith("setup", StringComparison.OrdinalIgnoreCase)) continue;
                    var version = FileVersionInfo.GetVersionInfo(file);
                    string? name = version.FileDescription ?? version.ProductName;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    entries.Add(new(name, "portable-candidate", null, file, Tool(name)));
                }
                if (depth < 3)
                    foreach (string child in Directory.EnumerateDirectories(path, "*", options)) directories.Enqueue((child, depth + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private static async Task<int> AddStartAppsAsync(List<Entry> entries, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("[Console]::OutputEncoding = [Text.Encoding]::UTF8; @(Get-StartApps) | ConvertTo-Json -Compress");
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        using var process = Process.Start(start);
        if (process is null) return 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return 0;
            using var json = JsonDocument.Parse(output);
            var items = json.RootElement.ValueKind == JsonValueKind.Array
                ? json.RootElement.EnumerateArray().ToArray() : [json.RootElement];
            foreach (var item in items)
            {
                string name = item.GetProperty("Name").GetString() ?? "";
                if (name.Length != 0)
                    entries.Add(new(name, "start-menu", item.GetProperty("AppID").GetString(), null, Tool(name)));
            }
            return items.Length;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill();
            return 0;
        }
    }

    internal static string Tool(string name)
    {
        if (name.StartsWith("Gowin V", StringComparison.OrdinalIgnoreCase) || name.Equals("gw_sh", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / gowin_synthesis";
        if (name.Equals("Git", StringComparison.OrdinalIgnoreCase) || name.Equals("Git for Windows", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / git";
        if (name.Equals("Node.js", StringComparison.OrdinalIgnoreCase) || name.Equals("Node.js JavaScript Runtime", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / node";
        if (name.StartsWith("Python 3.", StringComparison.OrdinalIgnoreCase) || name.Equals("Python", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / python";
        if (name.Equals("bsdtar archive tool", StringComparison.OrdinalIgnoreCase) || name.Equals("tar.exe", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / windows_tar";
        if (name.Equals("7-Zip Console", StringComparison.OrdinalIgnoreCase) || name.Equals("7z.exe", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / seven_zip";
        if (name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("FFmpeg", StringComparison.OrdinalIgnoreCase))
            return "native_recipe / ffmpeg_audio";
        if (name.Equals("Blender", StringComparison.OrdinalIgnoreCase) || name.Equals("blender.exe", StringComparison.OrdinalIgnoreCase))
            return "blender_workflow";
        if (Path.GetFileNameWithoutExtension(name).ToLowerInvariant() is "excel" or "winword" or "word" or "powerpnt" or "powerpoint")
            return "office_document_workflow";
        if (name.Contains("multisim", StringComparison.OrdinalIgnoreCase)) return "multisim_workflow";
        if (name.Contains("proteus", StringComparison.OrdinalIgnoreCase) || name.Equals("pds", StringComparison.OrdinalIgnoreCase))
            return "proteus_control";
        if (name.Contains("solidworks", StringComparison.OrdinalIgnoreCase)) return "solidworks";
        if (name.Contains("wps", StringComparison.OrdinalIgnoreCase)) return "wps_word / wps_excel";
        if (name.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Google Chrome", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Microsoft Edge", StringComparison.OrdinalIgnoreCase)) return "browser_cdp";
        if (name.Contains("keil", StringComparison.OrdinalIgnoreCase) || name.Contains("µVision", StringComparison.OrdinalIgnoreCase))
            return "keil_build";
        if (name.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("FormatFactory", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("格式工厂", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("画图", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Paint", StringComparison.OrdinalIgnoreCase))
            return "file_automation / inspect_window_uia";
        return "scan_window_controls";
    }
}
