using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostStage.Native;

namespace GhostStage.Core;

internal static class ControlProfile
{
    internal sealed record Selector(string? AutomationId, string? Name, string ControlType);
    internal sealed record Entry(WindowControlScan.Control Control, Selector? Selector);
    internal sealed record AppIdentity(string Executable, long Size, long VersionStamp, string WindowClass, string WindowTitle);
    internal sealed record Snapshot(int Schema, AppIdentity App, DateTimeOffset ScannedAt, bool Partial,
        Entry[] Controls, WindowControlScan.MenuItem[] NativeMenuItems);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static void Write(string name, IntPtr hwnd, uint pid, IReadOnlyList<WindowControlScan.Control> controls,
        IReadOnlyList<WindowControlScan.MenuItem> menus, bool partial)
    {
        string path = ProfilePath(name);
        var identity = Identity(hwnd, pid);
        var eligible = controls.Where(c => c.IsControlElement).ToArray();
        var counts = eligible.SelectMany(c => new (string Type, string? Id, string? Name)[]
            { (c.ControlType, c.AutomationId, c.Name), (c.ControlType, c.AutomationId, null), (c.ControlType, null, c.Name) })
            .GroupBy(key => key).ToDictionary(group => group.Key, group => group.Count());
        var entries = controls.Select(c => new Entry(c with { NativeHwnd = 0 }, SelectorFor(c))).ToArray();
        var snapshot = new Snapshot(1, identity, DateTimeOffset.UtcNow, partial, entries, menus.ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(snapshot, Options));
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }

        Selector? SelectorFor(WindowControlScan.Control control)
        {
            if (!control.IsControlElement || control.ControlType == "Unknown" ||
                (control.Name.Length == 0 && control.AutomationId.Length == 0)) return null;
            string? id = control.AutomationId.Length == 0 ? null : control.AutomationId;
            string? name = control.Name.Length == 0 ? null : control.Name;
            int matches = counts.GetValueOrDefault((control.ControlType, id, name));
            return matches == 1 ? new(id, name, control.ControlType) : null;
        }
    }

    public static Snapshot Load(string name, IntPtr hwnd = default, uint pid = 0)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(ProfilePath(name)), Options);
        if (snapshot is null || snapshot.Schema != 1) throw new InvalidOperationException("Invalid control profile format.");
        if (hwnd != IntPtr.Zero) Validate(snapshot.App, hwnd, pid);
        return snapshot;
    }

    public static void Validate(AppIdentity recorded, IntPtr hwnd, uint pid)
    {
        var current = Identity(hwnd, pid);
        if (!current.Executable.Equals(recorded.Executable, StringComparison.OrdinalIgnoreCase) || current.Size != recorded.Size ||
            current.VersionStamp != recorded.VersionStamp || current.WindowClass != SemanticWorkflow.ClassIdentity(recorded.WindowClass) ||
            current.WindowTitle != recorded.WindowTitle)
            throw new InvalidOperationException("The application executable or window identity changed. Scan the current window before using its recorded controls.");
    }

    public static object Query(string name, string? query, int? controlId, int offset, int limit)
    {
        var timer = Stopwatch.StartNew();
        var profile = Load(name);
        var items = profile.Controls.Where(c => (!controlId.HasValue || c.Control.Id == controlId.Value) &&
            (string.IsNullOrWhiteSpace(query) || c.Control.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             c.Control.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             c.Control.ControlType.Equals(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        return new { ok = true, name, source = "saved_profile", app = profile.App, profile.Partial, profile.ScannedAt,
            totalMatches = items.Length, controls = items.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToArray(),
            nativeMenuItems = profile.NativeMenuItems, elapsedMs = timer.ElapsedMilliseconds,
            boundsSpace = "window-relative physical pixels at scan time, observational only" };
    }

    internal static AppIdentity Identity(IntPtr hwnd, uint pid)
    {
        if (pid == 0 || Win32.GetWindowThreadProcessId(hwnd, out uint livePid) == 0 || livePid != pid)
            throw new InvalidOperationException("The application window is no longer available.");
        string path = SemanticWorkflow.ExecutablePath(pid) ?? throw new InvalidOperationException("Unable to read the target executable path.");
        var file = new FileInfo(path);
        string windowClass = SemanticWorkflow.ClassIdentity(Win32.GetWindowClassName(hwnd));
        if (windowClass.Length == 0) throw new InvalidOperationException("Unable to identify the target window class.");
        return new(path, file.Length, file.LastWriteTimeUtc.Ticks, windowClass, Win32.GetWindowTitle(hwnd));
    }

    private static string ProfilePath(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,64}\z") ||
            Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("Choose a control profile name of 1–64 ASCII letters, digits, underscores or hyphens.");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostStage", "control-profiles", name + ".json");
    }
}
