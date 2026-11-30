using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GhostStage.Core;

internal sealed record CrewChatMessage(
    long Id,
    string Time,
    string Sender,
    string Text);

/// <summary>
/// Shared local group-chat bus for User + DeepSeek + GPT (Codex) + Antigravity.
/// Eliminates manual copy-pasting between AI clients:
/// - Antigravity reads/posts via MCP tool `crew_chat` or HTTP `/chat`
/// - GPT (Codex CLI) & DeepSeek (DSH CLI) can be summoned on-demand right from the chatroom or MCP,
///   receiving the shared transcript and posting their replies back while animating their PixelCrew HUD avatars.
/// </summary>
internal static partial class CrewChatBus
{
    private static readonly object LockObj = new();
    private static readonly List<CrewChatMessage> Messages = new();
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "crew_chat.jsonl");
    public static readonly string MarkdownBoardPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "crew_chat.md");
    private static long _nextId = 1;
    private static int _gptBusy;
    private static int _dsBusy;
    private static string _activeWorkspace = DetectDefaultWorkspace();
    private static StageManager? _stage;
    private static Action? _ensurePipVisible;
    private static Func<Func<object?>, object?>? _uiInvoke;

    public static event Action? MessagesChanged;
    public static event Action? WorkspaceChanged;

    public static void AttachStage(StageManager stage, Func<Func<object?>, object?> uiInvoke, Action ensurePipVisible)
    {
        _stage = stage;
        _uiInvoke = uiInvoke;
        _ensurePipVisible = ensurePipVisible;
    }

    static CrewChatBus()
    {
        LoadFromDisk();
    }

    public static string ActiveWorkspace => _activeWorkspace;

    public static void SetWorkspace(string? path)
    {
        string next = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim();
        if (!string.IsNullOrEmpty(next) && !Directory.Exists(next)) return;
        _activeWorkspace = next;
        SyncWorkspaceMarkdown();
        ActivityLog.Record("CrewChat", "set_workspace", true, string.IsNullOrEmpty(next) ? "(通用闲聊)" : next);
        WorkspaceChanged?.Invoke();
    }

    public static string? WorkspaceMarkdownPath =>
        (!string.IsNullOrEmpty(_activeWorkspace) && Directory.Exists(_activeWorkspace))
            ? Path.Combine(_activeWorkspace, "CREW_CHAT.md")
            : null;

    public static List<string> ListWorkspaces()
    {
        var list = new List<string>();
        string root = @"E:\gemine output";
        if (Directory.Exists(root))
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d))
                    list.Add(dir);
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(_activeWorkspace) && Directory.Exists(_activeWorkspace) &&
            !list.Contains(_activeWorkspace, StringComparer.OrdinalIgnoreCase))
        {
            list.Insert(0, _activeWorkspace);
        }
        return list;
    }

    private static string DetectDefaultWorkspace()
    {
        string gs = @"E:\gemine output\GhostStage";
        if (Directory.Exists(gs)) return gs;
        return AppContext.BaseDirectory.TrimEnd('\\', '/');
    }

    public static bool IsGptBusy => Volatile.Read(ref _gptBusy) != 0;
    public static bool IsDeepSeekBusy => Volatile.Read(ref _dsBusy) != 0;

    public static CrewChatMessage Post(string sender, string text, bool stageMentionedApps = true)
    {
        string cleanSender = NormalizeSender(sender);
        string cleanText = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanText))
            cleanText = "(空消息)";

        CrewChatMessage msg;
        lock (LockObj)
        {
            msg = new CrewChatMessage(
                _nextId++,
                DateTime.Now.ToString("HH:mm:ss"),
                cleanSender,
                cleanText);
            Messages.Add(msg);
            if (Messages.Count > 120)
                Messages.RemoveRange(0, Messages.Count - 120);
            AppendToDisk(msg);
        }

        ActivityLog.Record("CrewChat", $"post:{cleanSender}", true,
            cleanText.Length > 80 ? cleanText[..80] + "..." : cleanText);
        MessagesChanged?.Invoke();

        // If the chat mentions needing a desktop app (and isn't a system notice), auto-stage that app into the PiP window!
        if (stageMentionedApps && !cleanSender.Equals("System", StringComparison.OrdinalIgnoreCase))
            TryAutoStageMentionedApp(cleanText);

        return msg;
    }

    private static readonly (string[] Keywords, string[] ProcessNames)[] AppRoutes =
    [
        (["chrome", "浏览器", "4399", "网页"], ["chrome", "msedge"]),
        (["wps", "word", "excel", "表格", "文档"], ["wps", "et", "wpp"]),
        (["proteus", "仿真"], ["PDS"]),
        (["solidworks", "建模", "三维"], ["SLDWORKS"]),
        (["keil", "单片机", "编译"], ["UV4"]),
        (["记事本", "notepad"], ["notepad"]),
        (["计算器", "calc"], ["CalculatorApp", "calc"])
    ];

    private static void TryAutoStageMentionedApp(string text)
    {
        if (_stage is null || _uiInvoke is null) return;
        string lower = text.ToLowerInvariant();
        // Only trigger auto-staging when the message expresses intent to open/use/operate an app
        bool hasActionIntent = lower.Contains("打开") || lower.Contains("用") || lower.Contains("安排")
            || lower.Contains("切水果") || lower.Contains("仿真") || lower.Contains("操作")
            || lower.Contains("启动") || lower.Contains("小窗") || lower.Contains("后台");
        if (!hasActionIntent) return;

        foreach (var (keywords, procs) in AppRoutes)
        {
            if (!keywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
                continue;

            var win = _stage.ListDesktopWindows().FirstOrDefault(w =>
                !w.IsStaged &&
                procs.Any(p => w.ProcessName.Equals(p, StringComparison.OrdinalIgnoreCase)));
            if (win is null) continue;

            var hwnd = new IntPtr(win.Hwnd);
            var staged = ((bool ok, string message, StagedWindow? window))_uiInvoke(() => _stage.StageWindow(hwnd))!;
            if (staged.ok && staged.window is not null)
            {
                _uiInvoke(() => { _ensurePipVisible?.Invoke(); return null; });
                Post("System", $"📺 检测到聊天需要用到「{staged.window.Title}」，已自动收进右下角画中画小窗（零抢鼠标后台待命）！");
            }
            break;
        }
    }

    private static DateTime _lastFileWriteUtc;

    public static List<CrewChatMessage> GetMessages(int limit = 40, long sinceId = 0)
    {
        SyncIfExternalUpdated();
        lock (LockObj)
        {
            return Messages
                .Where(m => m.Id > sinceId)
                .TakeLast(Math.Clamp(limit, 1, 120))
                .ToList();
        }
    }

    private static void SyncIfExternalUpdated()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var wt = File.GetLastWriteTimeUtc(StorePath);
            if (wt <= _lastFileWriteUtc) return;
            lock (LockObj)
            {
                if (wt <= _lastFileWriteUtc) return;
                Messages.Clear();
                _nextId = 1;
                foreach (var line in File.ReadLines(StorePath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var msg = JsonSerializer.Deserialize<CrewChatMessage>(line);
                    if (msg is not null)
                    {
                        Messages.Add(msg);
                        if (msg.Id >= _nextId) _nextId = msg.Id + 1;
                    }
                }
                if (Messages.Count > 120)
                    Messages.RemoveRange(0, Messages.Count - 120);
                _lastFileWriteUtc = wt;
            }
        }
        catch { }
    }

    public static void Clear()
    {
        lock (LockObj)
        {
            Messages.Clear();
            try { if (File.Exists(StorePath)) File.Delete(StorePath); } catch { }
            try { if (File.Exists(MarkdownBoardPath)) File.Delete(MarkdownBoardPath); } catch { }
        }
        MessagesChanged?.Invoke();
    }

    public static string BuildTranscript(int lastCount = 12)
    {
        var list = GetMessages(lastCount);
        if (list.Count == 0) return "(群聊暂无历史消息)";
        var sb = new StringBuilder();
        foreach (var m in list)
            sb.AppendLine($"[{m.Time}] {m.Sender}: {m.Text}");
        return sb.ToString().TrimEnd();
    }

    public static async Task<(bool ok, string message, CrewChatMessage? reply)> SummonGptAsync(string? instruction = null)
    {
        if (Interlocked.CompareExchange(ref _gptBusy, 1, 0) != 0)
            return (false, "GPT 正在思考回复中，请稍候...", null);

        string taskId = "gpt_chat";
        TaskProgressTracker.Start("群聊讨论中", 100, "GPT", taskId);
        TaskProgressTracker.Update(taskId, percent: 25, statusText: "阅读群聊记录...");

        try
        {
            string? codexJs = FindCodexJs();
            string? codexExe = FindCodexExe();
            if (codexJs is null && codexExe is null)
            {
                TaskProgressTracker.Finish(taskId, false, "未找到 codex CLI");
                return (false, "本机未找到 codex CLI，请确认 Codex 已安装。", null);
            }

            string transcript = BuildTranscript(14);
            string wsContext = string.IsNullOrEmpty(_activeWorkspace)
                ? "当前为通用讨论模式（未绑定特定代码仓库）。"
                : $"当前选定的讨论工作区/项目目录为：{_activeWorkspace}（你位于该目录，如讨论该项目可结合目录内真实代码发表有依据的观点）。";
            string extra = string.IsNullOrWhiteSpace(instruction) ? "" : $"\n补充指示：{instruction}";
            string prompt =
                $"你现在在「GhostStage 三大 AI 圆桌群聊」里，身份是【GPT (Codex)】。群里有 User（群主）、DeepSeek、Antigravity 和你。\n" +
                $"{wsContext}\n" +
                $"请阅读下面的最近群聊记录，直接以自然、简洁、有观点、接地气的中文回复（控制在 160 字以内，不要客套废话，直接输出你的发言正文）：{extra}\n\n" +
                $"--- 最近群聊记录 ---\n{transcript}\n--- 记录结束 ---";

            TaskProgressTracker.Update(taskId, percent: 55, statusText: "GPT 正在组织发言...");

            string workDir = (!string.IsNullOrEmpty(_activeWorkspace) && Directory.Exists(_activeWorkspace))
                ? _activeWorkspace.TrimEnd('\\', '/')
                : AppContext.BaseDirectory.TrimEnd('\\', '/');
            string outFile = Path.Combine(Path.GetTempPath(), $"gs_gpt_reply_{Guid.NewGuid():N}.txt");

            var psi = new ProcessStartInfo
            {
                FileName = codexJs is not null ? "node" : codexExe!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (codexJs is not null) psi.ArgumentList.Add(codexJs);
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add("--skip-git-repo-check");
            psi.ArgumentList.Add("--sandbox");
            psi.ArgumentList.Add("read-only");
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(workDir);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outFile);
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                TaskProgressTracker.Finish(taskId, false, "启动 codex 失败");
                return (false, "无法启动 Codex 进程。", null);
            }

            await using (var sw = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)))
            {
                await sw.WriteAsync(prompt);
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            bool exited = await Task.Run(() => proc.WaitForExit(90000));
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                TaskProgressTracker.Finish(taskId, false, "GPT 思考超时");
                return (false, "GPT 回复超时（>90s）。", null);
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            string replyText = File.Exists(outFile) ? (await File.ReadAllTextAsync(outFile, Encoding.UTF8)).Trim() : "";
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }

            if (proc.ExitCode != 0)
            {
                string error = string.IsNullOrWhiteSpace(stderr) ? $"Codex 退出码 {proc.ExitCode}" : ExtractLastNonEmptyText(stderr);
                if (error.Length > 240) error = error[..240] + "…";
                TaskProgressTracker.Finish(taskId, false, "GPT 回复失败");
                return (false, $"GPT 回复失败：{error}", null);
            }

            if (string.IsNullOrWhiteSpace(replyText))
                replyText = ExtractLastNonEmptyText(stdout);

            if (string.IsNullOrWhiteSpace(replyText))
            {
                string errSnippet = string.IsNullOrWhiteSpace(stderr) ? "未返回文本" : stderr.Trim();
                if (errSnippet.Length > 180) errSnippet = errSnippet[^180..];
                TaskProgressTracker.Finish(taskId, false, "GPT 回复失败");
                return (false, $"GPT 未返回有效发言：{errSnippet}", null);
            }

            var msg = Post("GPT", replyText);
            TaskProgressTracker.Finish(taskId, true, "GPT 已发言");
            return (true, "GPT 已回复到群聊。", msg);
        }
        catch (Exception ex)
        {
            TaskProgressTracker.Finish(taskId, false, "GPT 调用异常");
            return (false, $"调用 GPT 失败：{ex.Message}", null);
        }
        finally
        {
            Interlocked.Exchange(ref _gptBusy, 0);
        }
    }

    private static readonly HttpClient FastApiHttp = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly Regex DeepSeekApiKeyRegex = new(@"sk-[A-Za-z0-9]{16,}", RegexOptions.Compiled);

    private static string? ResolveDeepSeekApiKey()
    {
        string? key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        if (!string.IsNullOrWhiteSpace(key)) return key.Trim();
        try
        {
            string credPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", ".credentials.yaml");
            if (File.Exists(credPath))
            {
                var m = DeepSeekApiKeyRegex.Match(File.ReadAllText(credPath));
                if (m.Success) return m.Value;
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> TryCallDeepSeekApiDirectAsync(string prompt, int maxTokens = 260, CancellationToken ct = default)
    {
        string? key = ResolveDeepSeekApiKey();
        if (string.IsNullOrWhiteSpace(key)) return null;
        try
        {
            var payload = new
            {
                model = "deepseek-chat",
                messages = new[] { new { role = "user", content = prompt } },
                max_tokens = maxTokens,
                temperature = 0.7
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var resp = await FastApiHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                var msg = choices[0].GetProperty("message");
                if (msg.TryGetProperty("content", out var content))
                    return content.GetString()?.Trim();
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> RunDeepSeekHarnessAsync(string prompt, string workDir, CancellationToken ct)
    {
        string? dshJs = FindDshJs();
        if (dshJs is null) return null;
        using var process = Process.Start(CreateDeepSeekHarnessStartInfo(dshJs, prompt, workDir));
        if (process is null) return null;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
            await stderr;
            return process.ExitCode == 0 ? (await stdout).Trim() : null;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static ProcessStartInfo CreateDeepSeekHarnessStartInfo(string dshJs, string prompt, string workDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(dshJs);
        psi.ArgumentList.Add("--profile");
        psi.ArgumentList.Add("headless");
        psi.ArgumentList.Add(prompt);

        return psi;
    }

    public static async Task<(bool ok, string message, CrewChatMessage? reply)> SummonDeepSeekAsync(string? instruction = null)
    {
        if (Interlocked.CompareExchange(ref _dsBusy, 1, 0) != 0)
            return (false, "DeepSeek 正在思考回复中，请稍候...", null);

        string taskId = "ds_chat";
        TaskProgressTracker.Start("群聊讨论中", 100, "DeepSeek", taskId);
        TaskProgressTracker.Update(taskId, percent: 25, statusText: "阅读群聊记录...");

        try
        {
            string transcript = BuildTranscript(10);
            string wsContext = string.IsNullOrEmpty(_activeWorkspace)
                ? "当前为通用讨论模式（未绑定特定代码仓库）。"
                : $"当前选定的讨论工作区/项目目录为：{_activeWorkspace}（你位于该目录，如讨论该项目可结合实际工程情况发言）。";
            string extra = string.IsNullOrWhiteSpace(instruction) ? "" : $"\n补充指示：{instruction}";
            string prompt =
                $"你现在在「GhostStage 三大 AI 圆桌群聊」里，身份是【DeepSeek】。群里有 User（群主）、GPT、Antigravity 和你。" +
                $"{wsContext} " +
                $"重要规则：不要调用任何读取文件或命令行工具，直接根据下面的群聊记录，以自然、犀利、有观点的中文回复（控制在 150 字以内，只输出你的发言正文）：{extra}\n\n" +
                $"--- 最近群聊记录 ---\n{transcript}\n--- 记录结束 ---";

            // Fast-path: Direct DeepSeek HTTPS API (1~2s, skips Node.js + dsh cold start!)
            TaskProgressTracker.Update(taskId, percent: 55, statusText: "DeepSeek 极速直连思考中(1~3秒)...");
            string? fastReply = await TryCallDeepSeekApiDirectAsync(prompt);
            if (!string.IsNullOrWhiteSpace(fastReply))
            {
                var fastMsg = Post("DeepSeek", fastReply);
                TaskProgressTracker.Finish(taskId, true, "DeepSeek 已极速发言");
                return (true, "DeepSeek 已极速回复到群聊。", fastMsg);
            }

            string? dshJs = FindDshJs();
            if (dshJs is null)
            {
                TaskProgressTracker.Finish(taskId, false, "未找到 dsh CLI");
                return (false, "本机未找到 DeepSeek Harness (dsh) CLI。", null);
            }

            TaskProgressTracker.Update(taskId, percent: 60, statusText: "DeepSeek 正在思考回复...");

            string workDir = (!string.IsNullOrEmpty(_activeWorkspace) && Directory.Exists(_activeWorkspace))
                ? _activeWorkspace.TrimEnd('\\', '/')
                : AppContext.BaseDirectory.TrimEnd('\\', '/');

            using var proc = Process.Start(CreateDeepSeekHarnessStartInfo(dshJs, prompt, workDir));
            if (proc is null)
            {
                TaskProgressTracker.Finish(taskId, false, "启动 dsh 失败");
                return (false, "无法启动 DeepSeek 进程。", null);
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            bool exited = await Task.Run(() => proc.WaitForExit(90000));
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                TaskProgressTracker.Finish(taskId, false, "DeepSeek 思考超时");
                return (false, "DeepSeek 回复超时（>90s）。", null);
            }

            string stdout = (await stdoutTask).Trim();
            string stderr = (await stderrTask).Trim();

            if (string.IsNullOrWhiteSpace(stdout))
            {
                string errSnippet = string.IsNullOrWhiteSpace(stderr) ? "未返回文本" : stderr;
                if (errSnippet.Length > 180) errSnippet = errSnippet[^180..];
                TaskProgressTracker.Finish(taskId, false, "DeepSeek 回复失败");
                return (false, $"DeepSeek 未返回有效发言：{errSnippet}", null);
            }

            var msg = Post("DeepSeek", stdout);
            AiQuotaMonitor.TriggerRefreshAsync(forceDeepSeek: true);
            TaskProgressTracker.Finish(taskId, true, "DeepSeek 已发言");
            return (true, "DeepSeek 已回复到群聊。", msg);
        }
        catch (Exception ex)
        {
            TaskProgressTracker.Finish(taskId, false, "DeepSeek 调用异常");
            return (false, $"调用 DeepSeek 失败：{ex.Message}", null);
        }
        finally
        {
            Interlocked.Exchange(ref _dsBusy, 0);
        }
    }

    public static async Task<object> RunRoundtableAsync(string? topic = null)
    {
        if (!string.IsNullOrWhiteSpace(topic))
            Post("User", topic);

        // Structured debate pattern (inspired by ai-roundtable / argue / debate-hall-mcp):
        // Require explicit [支持]/[质疑]/[建议] stance to prevent sycophantic agreement
        var ds = await SummonDeepSeekAsync("进入圆桌辩论模式：请用 [观点] 或 [质疑] 开头，直击核心，提出你的真实立场，并可点名挑战 GPT 或 Antigravity。");
        var gpt = await SummonGptAsync("进入圆桌辩论模式：请阅读刚才 DeepSeek 和群里的发言，用 [支持]/[质疑]/[建议] 开头直接回应或反驳，不要盲目附和。");
        return new
        {
            ok = ds.ok || gpt.ok,
            markdownBoard = MarkdownBoardPath,
            deepseek = new { ds.ok, ds.message, reply = ds.reply },
            gpt = new { gpt.ok, gpt.message, reply = gpt.reply }
        };
    }

    private static string NormalizeSender(string sender)
    {
        string s = (sender ?? "User").Trim();
        if (s.Equals("gpt", StringComparison.OrdinalIgnoreCase) || s.Equals("codex", StringComparison.OrdinalIgnoreCase))
            return "GPT";
        if (s.Equals("deepseek", StringComparison.OrdinalIgnoreCase) || s.Equals("ds", StringComparison.OrdinalIgnoreCase))
            return "DeepSeek";
        if (s.Equals("antigravity", StringComparison.OrdinalIgnoreCase) || s.Equals("agy", StringComparison.OrdinalIgnoreCase) || s.Contains("反重力"))
            return "Antigravity";
        if (s.Equals("user", StringComparison.OrdinalIgnoreCase) || s.Equals("me", StringComparison.OrdinalIgnoreCase))
            return "User";
        return s;
    }

    private static string? FindCodexJs()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string candidate = Path.Combine(appData, "npm", "node_modules", "@openai", "codex", "bin", "codex.js");
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? FindCodexExe()
    {
        try
        {
            string winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(winApps))
            {
                foreach (var dir in Directory.GetDirectories(winApps, "OpenAI.Codex_*"))
                {
                    string exe = Path.Combine(dir, "app", "resources", "codex.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? FindDshJs()
    {
        try
        {
            string npxDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "npm-cache", "_npx");
            if (Directory.Exists(npxDir))
            {
                foreach (var dir in Directory.GetDirectories(npxDir))
                {
                    string binJs = Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
                    if (File.Exists(binJs)) return binJs;
                }
            }
        }
        catch { }
        return null;
    }

    private static string ExtractLastNonEmptyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        return lines.Count > 0 ? lines[^1].Trim() : string.Empty;
    }

    private static void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            foreach (var line in File.ReadLines(StorePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var msg = JsonSerializer.Deserialize<CrewChatMessage>(line);
                if (msg is not null)
                {
                    Messages.Add(msg);
                    if (msg.Id >= _nextId) _nextId = msg.Id + 1;
                }
            }
            if (Messages.Count > 120)
                Messages.RemoveRange(0, Messages.Count - 120);
        }
        catch { }
    }

    private static void AppendToDisk(CrewChatMessage msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.AppendAllText(StorePath, JsonSerializer.Serialize(msg) + Environment.NewLine, Encoding.UTF8);
            File.AppendAllText(MarkdownBoardPath, $"### [{msg.Time}] {msg.Sender}\n{msg.Text}\n\n", Encoding.UTF8);
            SyncWorkspaceMarkdown();
        }
        catch { }
    }

    public static void SyncWorkspaceMarkdown()
    {
        try
        {
            string? wsFile = WorkspaceMarkdownPath;
            if (string.IsNullOrEmpty(wsFile)) return;
            List<CrewChatMessage> snapshot;
            lock (LockObj) snapshot = Messages.ToList();

            var sb = new StringBuilder();
            sb.AppendLine("# GhostStage · AI 三人圆桌工作区会议纪要");
            sb.AppendLine();
            sb.AppendLine($"> 当前工作区：`{_activeWorkspace}` · 实时自动同步（由 GhostStage CrewChat 生成）");
            sb.AppendLine();
            foreach (var m in snapshot)
            {
                string badge = m.Sender switch
                {
                    "DeepSeek" => "🔵 DeepSeek",
                    "GPT" => "🟢 GPT (Codex)",
                    "Antigravity" => "🟣 Antigravity (组长)",
                    "User" => "👑 董事长",
                    _ => m.Sender
                };
                sb.AppendLine($"### [{m.Time}] {badge}");
                sb.AppendLine(m.Text);
                sb.AppendLine();
            }
            File.WriteAllText(wsFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }
}
