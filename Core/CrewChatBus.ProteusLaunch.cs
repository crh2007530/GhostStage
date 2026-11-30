using System.Diagnostics;
using GhostStage.Native;
using Microsoft.Win32;

namespace GhostStage.Core;

internal static partial class CrewChatBus
{
    private static async Task<uint> PrepareAssignmentProteusAsync(
        StageManager stage, Func<Func<object?>, object?> uiInvoke, CancellationToken ct)
    {
        var staged = stage.ListStagedWindows().FirstOrDefault(w =>
            w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase) && IsProteusMainWindow(w.Hwnd));
        if (staged is not null) return StageProteusWindow(staged.Hwnd, stage, uiInvoke, ct);

        var existing = stage.ListDesktopWindows().FirstOrDefault(w =>
            w.ProcessName.Equals("PDS", StringComparison.OrdinalIgnoreCase) && IsProteusMainWindow(new IntPtr(w.Hwnd)));
        if (existing is not null)
            return StageProteusWindow(new IntPtr(existing.Hwnd), stage, uiInvoke, ct);

        string executable = FindProteusExecutable()
            ?? throw new InvalidOperationException("找不到 Proteus 8 的 PDS.exe，请检查安装。");
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(CreateProteusStartInfo(executable))
            ?? throw new InvalidOperationException("无法启动 Proteus 8。");
        uint pid = (uint)process.Id;
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(35))
        {
            ct.ThrowIfCancellationRequested();
            IntPtr hwnd = FindProteusMainWindow(pid);
            if (hwnd != IntPtr.Zero) return StageProteusWindow(hwnd, stage, uiInvoke, ct);
            if (process.HasExited)
                throw new InvalidOperationException($"Proteus 启动后提前退出（退出码 {process.ExitCode}）。");
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Proteus 已启动，但未找到可托管的主窗口。请检查许可或初始化提示。");
    }

    private static ProcessStartInfo CreateProteusStartInfo(string executable) => new()
    {
        FileName = executable,
        WorkingDirectory = Path.GetDirectoryName(executable)!,
        UseShellExecute = false,
        WindowStyle = ProcessWindowStyle.Hidden
    };

    private static uint StageProteusWindow(IntPtr hwnd, StageManager stage,
        Func<Func<object?>, object?> uiInvoke, CancellationToken ct)
    {
        var (ok, message, window) = ((bool, string, StagedWindow?))uiInvoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (stage.PanicLocked) throw new OperationCanceledException();
            var staged = stage.StageWindow(hwnd, showHidden: true);
            if (staged.ok) _ensurePipVisible?.Invoke();
            return staged;
        })!;
        if (!ok || window is null) throw new InvalidOperationException($"Proteus 后台托管失败：{message}");
        return window.ProcessId;
    }

    internal static IntPtr FindProteusMainWindow(uint pid)
    {
        IntPtr result = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if (ownerPid != pid || !IsProteusMainWindow(hwnd)) return true;
            result = hwnd;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static async Task<string?> OpenAssignmentTemplateAsync(uint pid, string taskId, string folder,
        StageManager stage, Func<Func<object?>, object?> uiInvoke, CancellationToken ct)
    {
        string template = Path.Combine(AppContext.BaseDirectory, "ProteusBlank.pdsprj");
        if (!File.Exists(template)) return null;

        IntPtr main = FindProteusMainWindow(pid);
        if (main == IntPtr.Zero)
            throw new InvalidOperationException("无法找到用于打开原理图副本的 Proteus 主窗口。");

        string projectName = $"RC低通滤波_{taskId}";
        string project = Path.Combine(folder, projectName + ".pdsprj");
        File.Copy(template, project);
        ct.ThrowIfCancellationRequested();
        const uint wmCommand = 0x0111;
        if (!Win32.PostMessage(main, wmCommand, new IntPtr(0x202), IntPtr.Zero))
            throw new InvalidOperationException("Proteus 未接收打开工程的菜单请求。");

        var deadline = Stopwatch.StartNew();
        IntPtr dialog = IntPtr.Zero;
        while (deadline.Elapsed < TimeSpan.FromSeconds(8) && dialog == IntPtr.Zero)
        {
            ct.ThrowIfCancellationRequested();
            dialog = FindProteusOpenDialog(pid);
            if (dialog == IntPtr.Zero) await Task.Delay(150, ct);
        }
        if (dialog == IntPtr.Zero)
            throw new InvalidOperationException("Proteus 未出现标准打开工程对话框。请先检查旧工程是否还有保存提示。");

        StageProteusWindow(dialog, stage, uiInvoke, ct);
        var entry = BackgroundInteractor.SetText(dialog, project, automationId: "1148");
        if (!entry.Ok || !BackgroundInteractor.InspectTree(dialog, maxDepth: 8, maxNodes: 300)
            .Any(node => node.AutomationId == "1148" && string.Equals(node.Value, project, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("打开工程对话框中的完整路径无法核对。");

        ct.ThrowIfCancellationRequested();
        if (!Win32.PostMessage(dialog, wmCommand, new IntPtr(1), IntPtr.Zero))
            throw new InvalidOperationException("Proteus 未接收打开工程的确认请求。");

        deadline.Restart();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            ct.ThrowIfCancellationRequested();
            main = FindProteusMainWindow(pid);
            if (main != IntPtr.Zero && !Win32.IsWindowVisible(dialog) &&
                Win32.GetWindowTitle(main).Contains(projectName, StringComparison.OrdinalIgnoreCase))
            {
                StageProteusWindow(main, stage, uiInvoke, ct);
                return project;
            }
            await Task.Delay(200, ct);
        }
        throw new InvalidOperationException("未能确认已打开本次纯原理图副本，暂未启动 GPT。");
    }

    private static IntPtr FindProteusOpenDialog(uint pid)
    {
        IntPtr result = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            Win32.GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if (ownerPid != pid || Win32.GetWindowClassName(hwnd) != "#32770")
                return true;
            string title = Win32.GetWindowTitle(hwnd);
            if (!title.Contains("打开", StringComparison.Ordinal) && !title.Contains("加载Proteus工程", StringComparison.Ordinal) &&
                !title.Contains("Open", StringComparison.OrdinalIgnoreCase)) return true;
            result = hwnd;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsProteusMainWindow(IntPtr hwnd)
    {
        string title = Win32.GetWindowTitle(hwnd);
        return title.Contains("Proteus", StringComparison.OrdinalIgnoreCase)
            && Win32.GetWindowClassName(hwnd) != "#32770"
            && Win32.GetWindowRect(hwnd, out var rect) && rect.Width >= 400 && rect.Height >= 280;
    }

    internal static string? FindProteusExecutable()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var apps = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\PDS.EXE");
            if (apps?.GetValue(null) is string registered && File.Exists(registered.Trim('"')))
                return registered.Trim('"');

            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;
            foreach (string name in uninstall.GetSubKeyNames())
            {
                using var entry = uninstall.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is not string title ||
                    !title.StartsWith("Proteus 8", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.GetValue("InstallLocation") is not string location || string.IsNullOrWhiteSpace(location)) continue;
                string executable = Path.Combine(location.Trim().Trim('"'), "BIN", "PDS.exe");
                if (File.Exists(executable)) return executable;
            }
        }

        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string executable = Path.Combine(Environment.GetFolderPath(folder), "Labcenter Electronics",
                "Proteus 8 Professional", "BIN", "PDS.exe");
            if (File.Exists(executable)) return executable;
        }
        return null;
    }
}
