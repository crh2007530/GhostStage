using System.Text.Json;
using GhostStage.Native;

namespace GhostStage.Core;

internal sealed record RecoveryEntry(
    long Hwnd,
    string Title,
    uint ProcessId,
    int Left,
    int Top,
    int Right,
    int Bottom,
    long OriginalExStyle);

/// <summary>
/// Persists staged window metadata so that even if GhostStage crashes or is force-killed,
/// orphaned off-screen windows are automatically recovered on the next launch.
/// </summary>
internal static class RecoveryStore
{
    private static readonly string StoreDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage");

    private static readonly string StorePath = Path.Combine(StoreDir, "staged_recovery.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static string FilePath => StorePath;

    public static void Save(IEnumerable<StagedWindow> stagedWindows)
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            var list = stagedWindows.Select(w => new RecoveryEntry(
                w.Hwnd.ToInt64(),
                w.Title,
                w.ProcessId,
                w.OriginalRect.Left,
                w.OriginalRect.Top,
                w.OriginalRect.Right,
                w.OriginalRect.Bottom,
                w.OriginalExStyle.ToInt64())).ToList();

            if (list.Count == 0)
            {
                if (File.Exists(StorePath)) File.Delete(StorePath);
                return;
            }

            File.WriteAllText(StorePath, JsonSerializer.Serialize(list, Opts));
        }
        catch
        {
            // Never crash window management due to disk IO
        }
    }

    public static int RecoverOrphanedWindows()
    {
        if (!File.Exists(StorePath)) return 0;

        int recovered = 0;
        try
        {
            var json = File.ReadAllText(StorePath);
            var entries = JsonSerializer.Deserialize<List<RecoveryEntry>>(json) ?? [];
            foreach (var e in entries)
            {
                var hwnd = new IntPtr(e.Hwnd);
                if (!Win32.IsWindow(hwnd)) continue;

                var (pid, _) = Win32.GetProcessInfo(hwnd);
                if (pid != e.ProcessId) continue;

                Win32.SetWindowLongPtr64(hwnd, Win32.GWL_EXSTYLE, new IntPtr(e.OriginalExStyle));
                int w = Math.Max(100, e.Right - e.Left);
                int h = Math.Max(100, e.Bottom - e.Top);
                Win32.SetWindowPos(
                    hwnd,
                    Win32.HWND_TOP,
                    e.Left,
                    e.Top,
                    w,
                    h,
                    Win32.SWP_FRAMECHANGED | Win32.SWP_SHOWWINDOW | Win32.SWP_NOACTIVATE);
                recovered++;
            }

            File.Delete(StorePath);
        }
        catch
        {
            // ignore corrupted recovery file
        }
        return recovered;
    }
}
