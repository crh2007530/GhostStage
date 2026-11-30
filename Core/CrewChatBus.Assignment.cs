using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace GhostStage.Core;

internal static partial class CrewChatBus
{
    private static readonly object AssignmentLock = new();
    private static readonly string[] WaveformNames = ["波形_1kHz.png", "波形_2kHz.png"];
    private static readonly UTF8Encoding AssignmentEncoding = new(false);
    private static AssignmentRun? _assignment;
    private static int _assignmentPort;

    private sealed record AssignmentRun(string Id, string Folder, CancellationTokenSource Stop)
    {
        public HashSet<string> CapturedWaveforms { get; } = new(StringComparer.Ordinal);
        public bool ReportReceived { get; set; }
        public uint ProteusProcessId { get; set; }
    }

    public static void SetAssignmentPort(int port) => _assignmentPort = port;

    public static void CancelAssignment()
    {
        lock (AssignmentLock)
        {
            if (_assignment is { } job) _ = job.Stop.CancelAsync();
        }
    }

    public static async Task<(bool ok, string message)> ExecuteAssignmentAsync(string notice, string? noticePath)
    {
        if (string.IsNullOrWhiteSpace(notice) && noticePath is null) return (false, "请先提供作业通知。");
        if (_stage is null || _uiInvoke is null || _stage.PanicLocked || _assignmentPort == 0)
            return (false, "GhostStage 未就绪或已急停，请检查托盘控制面板。");

        string? codexJs = FindCodexJs();
        string? executable = codexJs is null ? FindCodexExe() : "node";
        string? ghostStageExe = Environment.ProcessPath;
        if (executable is null || ghostStageExe is null) return (false, "找不到本机 Codex CLI 或 GhostStage。");

        AssignmentRun job;
        lock (AssignmentLock)
        {
            if (_assignment is not null) return (false, "已有一项 GPT 后台作业正在执行。");
            if (_stage.PanicLocked) return (false, "GhostStage 已急停。");
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop)) return (false, "找不到当前用户的桌面目录。");
            string id = $"gpt_{Guid.NewGuid():N}"[..12];
            string folder = Path.Combine(desktop, "Proteus RC 滤波作业");
            if (Path.Exists(folder)) folder += $" {DateTime.Now:yyyyMMdd-HHmmss} {id[4..]}";
            job = new AssignmentRun(id, folder, new CancellationTokenSource(TimeSpan.FromMinutes(20)));
            _assignment = job;
        }

        var ct = job.Stop.Token;
        TaskProgressTracker.Start("Proteus 作业执行", 100, "GPT", job.Id);
        (bool ok, string message) result = (false, "未完成");
        try
        {
            ct.ThrowIfCancellationRequested();
            Post("User", noticePath is null ? notice : $"作业通知：{Path.GetFileName(noticePath)}\n{notice}".Trim(),
                stageMentionedApps: false);
            PostAssignment(job, "System", 3, "正在准备 Proteus 后台窗口。");
            uint proteusPid = await PrepareAssignmentProteusAsync(_stage, _uiInvoke, ct);
            lock (AssignmentLock) job.ProteusProcessId = proteusPid;
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(job.Folder);
            string? preparedProject = await OpenAssignmentTemplateAsync(proteusPid, job.Id, job.Folder, _stage, _uiInvoke, ct);
            if (preparedProject is not null)
                PostAssignment(job, "System", 5, $"已打开纯原理图作业副本：{Path.GetFileName(preparedProject)}");
            PostAssignment(job, "System", 5, $"Proteus 已进入后台舞台，正在启动 GPT。桌面交付目录：{job.Folder}");

            var start = CreateAssignmentStartInfo(executable, codexJs, ghostStageExe, _assignmentPort, job.Folder, job.Id);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Codex CLI。");
            var stderr = process.StandardError.ReadToEndAsync();
            string? summary;
            try
            {
                await process.StandardInput.WriteAsync(BuildAssignmentPrompt(job, notice, noticePath, preparedProject).AsMemory(), ct);
                process.StandardInput.Close();
                var events = await ReadAssignmentEventsAsync(process.StandardOutput, job, ct);
                await process.WaitForExitAsync(ct);
                await stderr;
                if (process.ExitCode == 0 && !events.completed)
                    throw new InvalidOperationException("Codex 未返回一轮完整的执行结果。");
                summary = events.summary;
            }
            finally
            {
                process.StandardInput.Close();
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }

            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(summary))
                Post("GPT", $"[{job.Id}] {summary}", stageMentionedApps: false);
            if (process.ExitCode != 0)
                result = (false, $"Codex 退出码 {process.ExitCode}，请检查本机登录、额度及 MCP 连接。");
            else
            {
                string? missing;
                lock (AssignmentLock) missing = CheckAssignmentDeliverables(job);
                result = missing is null
                    ? (true, "工程、两张后台截图及报告文件检查通过，已收到 DeepSeek 回执。")
                    : (false, $"交付检查未通过：{missing}");
            }
        }
        catch (OperationCanceledException)
        {
            result = (false, "作业已因急停、退出或超过 20 分钟而停止，已生成的文件保留。");
        }
        catch (Exception ex)
        {
            result = (false, $"GPT 作业执行失败：{ex.Message}");
        }
        finally
        {
            TaskProgressTracker.Finish(job.Id, result.ok, result.message);
            Post("System", $"[{job.Id}] {result.message}\n桌面交付目录：{job.Folder}", stageMentionedApps: false);
            lock (AssignmentLock)
            {
                _assignment = null;
                job.Stop.Dispose();
            }
        }
        return result;
    }

    private static ProcessStartInfo CreateAssignmentStartInfo(string executable, string? codexJs,
        string ghostStageExe, int port, string folder, string id)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = AssignmentEncoding,
            StandardOutputEncoding = AssignmentEncoding,
            StandardErrorEncoding = AssignmentEncoding
        };
        if (codexJs is not null) start.ArgumentList.Add(codexJs);
        // Clicking Execute grants this job-scoped MCP connection. The server still checks the active ID and assigned Proteus PID.
        string mcp = $"mcp_servers.ghoststage={{command={JsonSerializer.Serialize(ghostStageExe)},args=[\"--mcp-stdio\",\"--port\",\"{port}\",\"--assignment-id\",\"{id}\"],required=true,default_tools_approval_mode=\"approve\",tool_timeout_sec=120,enabled_tools=[\"list_windows\",\"stage_window\",\"inspect_window_uia\",\"act_window\",\"computer_use\",\"capture_staged_window\",\"get_firewall_stats\",\"proteus_control\",\"crew_chat\"]}}";
        foreach (string arg in new[] { "exec", "--ignore-user-config", "--skip-git-repo-check", "--ephemeral",
            "--cd", folder, "--sandbox", "workspace-write", "-c", "windows.sandbox=\"unelevated\"",
            "-c", "approval_policy=\"never\"", "-c", mcp, "--json", "-" })
            start.ArgumentList.Add(arg);
        return start;
    }

    private static string BuildAssignmentPrompt(AssignmentRun job, string notice, string? noticePath, string? preparedProject) => $$"""
        这是用户从 GhostStage 圆桌明确提交的 Proteus 作业。任务编号 {{job.Id}}，桌面交付目录也是当前工作目录：{{job.Folder}}
        用户通知文件（如存在，读取其中的作业正文）：{{JsonSerializer.Serialize(noticePath)}}
        用户输入：{{notice}}

        作业入口已准备好 Proteus 后台窗口。只使用已配置的 GhostStage MCP 操作所分配的 Proteus 窗口及其仪器对话框。所有窗口操作传入显式 hwnd。
        纯原理图作业副本路径：{{JsonSerializer.Serialize(preparedProject)}}。如果有该路径，已由 GhostStage 打开，直接在该副本画图，不要再打开新建向导。若没有该路径，使用 new_project 打开向导；用 Enter 逐页确认原理图、无 PCB、无固件的默认配置，跳过在向导中编辑文件名和路径，随后使用 save_project_as 在标准文件对话框中填入完整路径并核对文件。不要改动用户旧工程。
        窗口找不到或截图失败时，先调用 list_windows 让 GhostStage 恢复后台窗口，并从结果重新取句柄，再尝试截图。
        保持前台焦点与物理鼠标键盘归用户。禁止前台自动化、发送游戏输入、捕获游戏或整块屏幕。
        没有可用的 Proteus 窗口或后台操作失败时，明确报告阻塞，保留已有文件。禁止模拟结果、伪造截图或用理论值代填。

        在 Proteus 后台实际画图并保存可重跑的 .pdsprj 到交付目录根目录，按通知分别跑 1 kHz 与 2 kHz，保持时基和量程。
        每次用 capture_staged_window 对实际的 Proteus 示波器窗口截图，传入 taskId="{{job.Id}}" 和 fileName（"波形_1kHz.png" 或 "波形_2kHz.png"）。
        从真实示波器画面读出输入周期、输入峰峰值、输出峰峰值并计算增益。建议顺手保留电路图，供报告使用。
        用 crew_chat 的 assignment_report 动作，传入 taskId="{{job.Id}}"，text 写明通知要求、实测读数及截图中可核对的依据。
        DeepSeek 这个接口接收的是文字数据。用实际返回的 DeepSeek 原稿整理成交付目录的「实验报告.docx」，在报告中加入原始电路图和两张实际波形截图。
        开始画图、两次仿真结束、报告装配等节点，通过 crew_chat 的 assignment_progress 动作传入 taskId 和简短 text 回报当前已发生的进度。
        全部交付文件写在分配的目录里，禁止覆盖其他任务。最后检查文件可用性，并如实给出完成和受阻项。
        """;

    private static async Task<(bool completed, string? summary)> ReadAssignmentEventsAsync(StreamReader stdout, AssignmentRun job, CancellationToken ct)
    {
        string? summary = null;
        bool completed = false;
        while (await stdout.ReadLineAsync(ct) is { } line)
        {
            try
            {
                using var eventDoc = JsonDocument.Parse(line);
                var evt = eventDoc.RootElement;
                string? type = evt.GetProperty("type").GetString();
                if (type == "turn.started")
                    PostAssignment(job, "System", 10, "GPT 已接单，正在读取通知和检查 Proteus 窗口。");
                if (type == "turn.completed") completed = true;
                if (type == "item.completed" && evt.TryGetProperty("item", out var item)
                    && item.GetProperty("type").GetString() == "agent_message")
                    summary = item.GetProperty("text").GetString();
            }
            catch (JsonException) { }
            catch (KeyNotFoundException) { }
        }
        return (completed, summary);
    }

    private static AssignmentRun? GetAssignment(string id) =>
        _assignment is { } job && job.Id == id && !job.Stop.IsCancellationRequested ? job : null;

    public static uint GetAssignmentProteusProcessId(string id)
    {
        lock (AssignmentLock) return GetAssignment(id)?.ProteusProcessId ?? 0;
    }

    private static void PostAssignment(AssignmentRun job, string sender, int? percent, string text)
    {
        TaskProgressTracker.Update(job.Id, percent: percent, statusText: text);
        Post(sender, $"[{job.Id}] {text}", stageMentionedApps: false);
    }

    public static bool ReportAssignmentProgress(string id, string text)
    {
        lock (AssignmentLock)
        {
            if (GetAssignment(id) is not { } job || string.IsNullOrWhiteSpace(text)) return false;
            PostAssignment(job, "GPT", null, text.Length <= 320 ? text : text[..320] + "…");
            return true;
        }
    }

    public static string? SaveAssignmentWaveform(string id, string name, byte[] png)
    {
        lock (AssignmentLock)
        {
            if (GetAssignment(id) is not { } job || !WaveformNames.Contains(name, StringComparer.Ordinal)
                || job.ReportReceived || IsDeepSeekBusy) return null;
            string path = Path.Combine(job.Folder, name);
            bool previousCapture = job.CapturedWaveforms.Contains(name);
            using var file = new FileStream(path, previousCapture ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
            file.Write(png);
            job.CapturedWaveforms.Add(name);
            return path;
        }
    }

    public static async Task<(bool ok, string message, CrewChatMessage? reply)> DraftAssignmentReportAsync(string id, string evidence)
    {
        AssignmentRun job;
        CancellationToken ct;
        lock (AssignmentLock)
        {
            if (GetAssignment(id) is not { } active) return (false, "没有匹配的运行中作业。", null);
            job = active;
            if (job.ReportReceived) return (false, "本作业已收到 DeepSeek 报告。", null);
            if (job.CapturedWaveforms.Count != WaveformNames.Length || !HasAssignmentProject(job))
                return (false, "请先保存 Proteus 工程及两张真实后台波形截图。", null);
            if (string.IsNullOrWhiteSpace(evidence) || evidence.Length > 6000)
                return (false, "请提交 6000 字符以内的实测数据和读数依据。", null);
            ct = job.Stop.Token;
        }
        if (Interlocked.CompareExchange(ref _dsBusy, 1, 0) != 0)
            return (false, "DeepSeek 正忙，请稍后重试。", null);
        try
        {
            PostAssignment(job, "GPT", 70, $"已将仿真数据交给 DeepSeek：\n{evidence}");
            string prompt = $"""
                根据以下交接记录写一份中文 Proteus RC 滤波仿真实验报告正文。
                只处理文字交接提供的数据，保留实际读数和单位。图片由 GPT 装入 Word，正文标明图位。
                区分实测和理论，数据缺失或读数不可信时说明缺项。只输出正文，不调用工具。

                {evidence}
                """;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(100));
            string? report = await TryCallDeepSeekApiDirectAsync(prompt, maxTokens: 1800, ct: deadline.Token);
            if (string.IsNullOrWhiteSpace(report) && !deadline.IsCancellationRequested)
                report = await RunDeepSeekHarnessAsync(prompt, job.Folder, deadline.Token);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(report)) return (false, "DeepSeek 未返回有效报告。", null);
            lock (AssignmentLock)
            {
                if (GetAssignment(id) != job) return (false, "作业已结束。", null);
                var reply = Post("DeepSeek", $"[{job.Id}] {report}", stageMentionedApps: false);
                job.ReportReceived = true;
                TaskProgressTracker.Update(job.Id, percent: 85, statusText: "DeepSeek 已回传报告正文。");
                return (true, "已收到 DeepSeek 报告正文。", reply);
            }
        }
        catch (OperationCanceledException) { return (false, "DeepSeek 报告任务超时或已取消。", null); }
        catch (Exception ex) { return (false, $"DeepSeek 报告调用失败：{ex.GetType().Name}。", null); }
        finally { Interlocked.Exchange(ref _dsBusy, 0); }
    }

    private static bool HasAssignmentProject(AssignmentRun job) =>
        Directory.EnumerateFiles(job.Folder, "*.pdsprj").Any(path => new FileInfo(path).Length > 0);

    private static string? CheckAssignmentDeliverables(AssignmentRun job)
    {
        if (!HasAssignmentProject(job)) return "缺少 Proteus 工程。";
        if (!WaveformNames.All(name => job.CapturedWaveforms.Contains(name) && File.Exists(Path.Combine(job.Folder, name))))
            return "缺少由 GhostStage 保存的波形截图。";
        if (!job.ReportReceived) return "没有 DeepSeek 的报告回执。";
        string path = Path.Combine(job.Folder, "实验报告.docx");
        if (!File.Exists(path)) return "缺少实验报告.docx。";
        using var report = ZipFile.OpenRead(path);
        return report.GetEntry("word/document.xml") is not null
            && report.Entries.Count(e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal) && e.Length > 0) >= 2
            ? null : "Word 报告正文或插图缺失。";
    }
}
