using System.Diagnostics;
using System.Text.RegularExpressions;
using GhostStage.Core;

namespace GhostStage.Engines;

/// <summary>
/// Specialized zero-hijack engine for Embedded Engineering workflows:
/// 1) Keil uVision5 (UV4.exe) headless CLI build (-b / -r) with structured error/warning parsing
/// 2) Proteus 8 Professional (PDS.exe) silent UIA simulation control (play/stop/pause/step/restart_sim/schematic/pick_parts)
/// </summary>
internal static class EmbeddedEngine
{
    public static string? FindKeilExecutable()
    {
        var candidates = new[]
        {
            @"E:\Keil5\UV4\UV4.exe",
            @"C:\Keil_v5\UV4\UV4.exe",
            @"D:\Keil_v5\UV4\UV4.exe",
            @"D:\Keil5\UV4\UV4.exe",
            @"C:\Keil5\UV4\UV4.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static object ExecuteKeil(string action, string? projectPath = null, bool rebuild = false)
    {
        string? uv4 = FindKeilExecutable();
        string act = (action ?? "status").Trim().ToLowerInvariant();

        if (act == "status")
        {
            return new
            {
                ok = true,
                installed = uv4 is not null,
                uv4Path = uv4 ?? string.Empty,
                hasC51 = uv4 is not null && Directory.Exists(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(uv4)!)!, "C51")),
                hasArm = uv4 is not null && Directory.Exists(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(uv4)!)!, "ARM"))
            };
        }

        if (uv4 is null)
            return new { ok = false, message = "Keil UV4.exe not found on this machine." };

        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
            return new { ok = false, message = $"Keil project file not found: {projectPath}" };

        string fullProj = Path.GetFullPath(projectPath);
        string logFile = Path.Combine(Path.GetTempPath(), $"ghoststage_keil_{Guid.NewGuid():N}.log");
        string flag = rebuild ? "-r" : "-b";

        try
        {
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = uv4,
                Arguments = $"{flag} \"{fullProj}\" -j0 -o \"{logFile}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (proc is null)
                return new { ok = false, message = "Failed to launch UV4.exe." };

            bool exited = proc.WaitForExit(60000);
            sw.Stop();
            if (!exited)
            {
                try { proc.Kill(); } catch { }
                return new { ok = false, message = "Keil build timed out after 60s." };
            }

            string logText = File.Exists(logFile) ? File.ReadAllText(logFile) : string.Empty;
            try { if (File.Exists(logFile)) File.Delete(logFile); } catch { }

            // UV4 exit codes: 0 = no errors/warnings, 1 = warnings only, 2+ = errors
            bool buildOk = proc.ExitCode <= 1;
            int errors = 0, warnings = 0;
            var m = Regex.Match(logText, @"(\d+)\s+Error\(s\),\s+(\d+)\s+Warning\(s\)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                int.TryParse(m.Groups[1].Value, out errors);
                int.TryParse(m.Groups[2].Value, out warnings);
            }

            ActivityLog.Record("Keil", rebuild ? "rebuild" : "build", buildOk, $"{Path.GetFileName(fullProj)} ({sw.ElapsedMilliseconds}ms, err={errors}, warn={warnings})");
            return new
            {
                ok = buildOk,
                channel = "keil-uv4-cli",
                exitCode = proc.ExitCode,
                elapsedMs = sw.ElapsedMilliseconds,
                errors,
                warnings,
                log = logText.Length > 2000 ? logText[^2000..] : logText
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, channel = "keil-uv4-cli", message = ex.Message };
        }
    }

    public static object ExecuteProteus(StageManager stage, string action, long hwndOverride = 0)
    {
        IntPtr hwnd = hwndOverride != 0
            ? new IntPtr(hwndOverride)
            : FindProteusMainHwnd(stage);

        string act = (action ?? "status").Trim().ToLowerInvariant();
        if (act == "status")
        {
            return new
            {
                ok = true,
                running = hwnd != IntPtr.Zero,
                hwnd = hwnd.ToInt64(),
                title = hwnd != IntPtr.Zero ? Native.Win32.GetWindowTitle(hwnd) : string.Empty
            };
        }

        if (hwnd == IntPtr.Zero)
            return new { ok = false, channel = "proteus-uia", message = "Proteus 8 (PDS.EXE) window is not currently open." };

        int menuCommand = act switch
        {
            "new_project" => 0x200,
            "open_project" => 0x202,
            "save_project" => 0x204,
            "save_project_as" => 0x205,
            "pick_parts" => 0x0d0,
            "start_sim" => 0x240,
            "stop_sim" => 0x246,
            _ => 0
        };
        if (menuCommand != 0)
        {
            var (_, processName) = Native.Win32.GetProcessInfo(hwnd);
            if (!processName.Equals("PDS", StringComparison.OrdinalIgnoreCase) ||
                !Native.Win32.GetWindowClassName(hwnd).StartsWith("LX_APPLN_", StringComparison.Ordinal))
                return new { ok = false, message = "This action needs the main Proteus 8 window." };
            bool posted = Native.Win32.PostMessage(hwnd, 0x0111, new IntPtr(menuCommand), IntPtr.Zero);
            ActivityLog.Record("Proteus", act, posted, $"Queued main menu command {menuCommand:X}.");
            return new { ok = posted, channel = "proteus-wm-command", action = act,
                message = posted ? "Command queued. Re-list Proteus windows and verify the dialog." : "Proteus rejected the menu command." };
        }

        if (act == "restart_sim")
        {
            var stopRes = BackgroundInteractor.ClickElement(hwnd, automationId: "Item 603");
            Thread.Sleep(350);
            var playRes = BackgroundInteractor.ClickElement(hwnd, automationId: "Item 600");
            ActivityLog.Record("Proteus", "restart_sim", playRes.Ok, $"stop={stopRes.Ok}, play={playRes.Ok}");
            return new { ok = playRes.Ok, channel = "proteus-uia", action = "restart_sim", stopOk = stopRes.Ok, playOk = playRes.Ok };
        }

        string? autoId = act switch
        {
            "play" or "run" => "Item 600",
            "step" => "Item 601",
            "pause" => "Item 602",
            "stop" => "Item 603",
            "schematic" => "Item 8511",
            "zoom_all" => "Item 331",
            _ => null
        };

        if (autoId is null)
            return new { ok = false, message = $"Unknown proteus action '{action}'. Supported: status, new_project, open_project, save_project, save_project_as, play, step, pause, stop, start_sim, stop_sim, restart_sim, schematic, pick_parts, zoom_all." };

        var res = BackgroundInteractor.ClickElement(hwnd, automationId: autoId);
        ActivityLog.Record("Proteus", act, res.Ok, $"{autoId} ({res.Channel})");
        return new { ok = res.Ok, channel = res.Channel, action = act, automationId = autoId, message = res.Message };
    }

    private static IntPtr FindProteusMainHwnd(StageManager stage)
    {
        var staged = stage.ListStagedWindows().FirstOrDefault(w =>
            w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase));
        if (staged is not null) return staged.Hwnd;

        var desktop = stage.ListDesktopWindows().FirstOrDefault(w =>
            w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase) &&
            !w.Title.Equals("Pick Devices", StringComparison.OrdinalIgnoreCase));
        return desktop is not null ? new IntPtr(desktop.Hwnd) : IntPtr.Zero;
    }
}
