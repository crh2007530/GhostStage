using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace GhostStage.Core;

internal static class MultisimWorkflow
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const string Recipe = "divider_dc";
    private const string ProjectRecipe = "editable_divider_dc";

    public static async Task<(bool Ok, object Result)> RunAsync(StageManager stage, JsonElement args, CancellationToken token,
        string? recipeDirectory = null)
    {
        if (!Gate.Wait(0)) return (false, new { ok = false, message = "Multisim verification is already running." });
        string? output = null;
        try
        {
            var root = FileAutomation.LocalPath(args.GetProperty("outputRoot").GetString());
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string executable = Path.Combine(programs, "National Instruments", "Circuit Design Suite 14.3", "multisim.exe");
            if (!File.Exists(executable)) throw new FileNotFoundException("NI Multisim 14.3 was not found.", executable);
            var waitForExit = Stopwatch.StartNew();
            while (true)
            {
                var existing = Process.GetProcessesByName("multisim");
                foreach (var process in existing) process.Dispose();
                if (existing.Length == 0) break;
                if (waitForExit.Elapsed >= TimeSpan.FromSeconds(8))
                    throw new InvalidOperationException("An existing Multisim session is open.");
                if (stage.PanicLocked) throw new OperationCanceledException("GhostStage is stopped.");
                await Task.Delay(200, token);
            }

            string action = args.GetProperty("action").GetString() ?? "";
            bool projectMode = action is "run_project_and_save" or "replay_project";
            bool save = action is "run_and_save" or "run_project_and_save";
            string name = args.GetProperty("name").GetString() ?? "";
            string store = recipeDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GhostStage", "workflows", "multisim");
            string recipe = FileAutomation.WorkflowPath(store, name);
            string expected = projectMode ? ProjectRecipe : Recipe;
            switch (action)
            {
                case "run_and_save" or "run_project_and_save" when !File.Exists(recipe): break;
                case "replay" or "replay_project" when JsonSerializer.Deserialize<string>(File.ReadAllText(recipe)) == expected: break;
                default: throw new InvalidOperationException("Use a new name to save a divider workflow, or replay a matching saved workflow.");
            }

            output = Path.Combine(root, $"multisim-{Guid.NewGuid():N}");
            Directory.CreateDirectory(output);
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "SysWOW64", "WindowsPowerShell", "v1.0", "powershell.exe");
            string? inspector = null;
            if (projectMode)
            {
                string template = Path.Combine(AppContext.BaseDirectory, "adapters", "multisim", "divider-template.ms14");
                MultisimDesign.ReadDivider(template);
                File.Copy(template, Path.Combine(output, "candidate.ms14"));
                inspector = Environment.ProcessPath ?? throw new InvalidOperationException("GhostStage executable path unavailable.");
            }
            string worker = BuildWorkerCommand(output, executable, inspector);
            await RunIsolatedAsync(shell, worker, output, programs, stage, token);
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "verification.json"), token));
            if (save)
            {
                Directory.CreateDirectory(store);
                using var file = new FileStream(recipe, FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(file, expected);
            }
            return (true, new { ok = true, output, recipe, name, action, screenshots = 0, verification = receipt.RootElement.Clone() });
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException or KeyNotFoundException or JsonException or OperationCanceledException
            or InvalidDataException or System.Xml.XmlException)
        {
            return (false, new { ok = false, output, message = error.Message });
        }
        finally { Gate.Release(); }
    }

    private static string BuildWorkerCommand(string output, string executable, string? inspector)
    {
        using var resource = typeof(MultisimWorkflow).Assembly.GetManifestResourceStream("GhostStage.MultisimWorker")
            ?? throw new InvalidOperationException("The Multisim worker is missing from GhostStage.");
        using var reader = new StreamReader(resource);
        static string Literal(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";
        string command = $"& {{\n{reader.ReadToEnd()}\n}} -Output {Literal(output)} -Executable {Literal(executable)}";
        if (inspector is not null) command += $" -ProjectInspector {Literal(inspector)}";
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
    }

    private static async Task RunIsolatedAsync(string shell, string worker, string output, string programs,
        StageManager stage, CancellationToken token)
    {
        string desktopName = $"GhostStage-Multisim-{Guid.NewGuid():N}";
        IntPtr desktop = CreateDesktop(desktopName, null, IntPtr.Zero, 0, 0xC00CF, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        IntPtr job = IntPtr.Zero;
        ProcessInfo process = default;
        bool assigned = false;
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
            vars[(string)item.Key] = (string)item.Value!;
        vars["CommonProgramFiles"] = Path.Combine(programs, "Common Files");
        vars["ALLUSERSPROFILE"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        IntPtr environment = Marshal.StringToHGlobalUni(string.Join('\0', vars.Select(entry => $"{entry.Key}={entry.Value}")) + "\0\0");
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            uint restrictions = 0xDF;
            if (job == IntPtr.Zero || !SetInformationJobObject(job, 4, ref restrictions, sizeof(uint))) throw new Win32Exception();
            var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = $"WinSta0\\{desktopName}" };
            var command = new StringBuilder($"\"{shell}\" -NoProfile -STA -NonInteractive -EncodedCommand {worker}");
            if (stage.PanicLocked) throw new OperationCanceledException("GhostStage is stopped.");
            if (!CreateProcess(shell, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000404, environment, output, ref startup, out process))
                throw new Win32Exception();
            if (!AssignProcessToJobObject(job, process.Process)) throw new Win32Exception();
            assigned = true;
            if (ResumeThread(process.Thread) == uint.MaxValue) throw new Win32Exception();
            var timer = Stopwatch.StartNew();
            while (WaitForSingleObject(process.Process, 0) == 258)
            {
                token.ThrowIfCancellationRequested();
                if (stage.PanicLocked || timer.Elapsed > TimeSpan.FromSeconds(60))
                    throw new OperationCanceledException("The isolated Multisim worker was stopped.");
                await Task.Delay(125, token);
            }
            if (!GetExitCodeProcess(process.Process, out uint status) || status != 0)
            {
                string diagnostic = Path.Combine(output, "error.txt");
                throw new IOException(File.Exists(diagnostic) ? File.ReadAllText(diagnostic) : $"Multisim worker exited with status {status}.");
            }
        }
        finally
        {
            if (assigned) TerminateJobObject(job, 0);
            else if (process.Process != IntPtr.Zero) TerminateProcess(process.Process, 1);
            if (process.Thread != IntPtr.Zero) CloseHandle(process.Thread);
            if (process.Process != IntPtr.Zero) CloseHandle(process.Process);
            if (job != IntPtr.Zero) CloseHandle(job);
            Marshal.FreeHGlobal(environment);
            CloseDesktop(desktop);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedLength;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public uint Pid, Tid; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktop(string name, string? device, IntPtr mode, uint flags, uint access, IntPtr attrs);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcess(string exe, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref Startup startup, out ProcessInfo info);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int cls, ref uint data, uint len);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(IntPtr process, out uint status);
    [DllImport("kernel32")] private static extern bool TerminateJobObject(IntPtr job, uint status);
    [DllImport("kernel32")] private static extern bool TerminateProcess(IntPtr process, uint status);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
}
