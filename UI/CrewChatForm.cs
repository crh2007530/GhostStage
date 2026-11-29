using GhostStage.Core;

namespace GhostStage.UI;

/// <summary>
/// Floating dark-mode 3-AI Roundtable Group Chat window (User + DeepSeek + GPT + Antigravity).
/// Connected directly to CrewChatBus so Antigravity can join via MCP `crew_chat`,
/// while GPT (Codex CLI) and DeepSeek (DSH CLI) can be summoned with 1 click — zero copy-pasting!
/// </summary>
internal sealed class CrewChatForm : Form
{
    private readonly RichTextBox _chatBox;
    private readonly TextBox _inputBox;
    private readonly Button _sendBtn;
    private readonly Button _gptBtn;
    private readonly Button _dsBtn;
    private readonly Button _roundBtn;
    private readonly Button _clearBtn;
    private readonly Label _statusLabel;
    private long _lastRenderedId;

    public CrewChatForm()
    {
        Text = "GhostStage · AI 三人圆桌群聊 (DeepSeek · GPT · Antigravity)";
        StartPosition = FormStartPosition.Manual;
        Size = new Size(520, 440);
        MinimumSize = new Size(440, 340);
        TopMost = true;
        BackColor = Color.FromArgb(18, 20, 28);
        ForeColor = Color.FromArgb(230, 236, 248);
        Font = new Font("Microsoft YaHei UI", 9.5f);

        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(Math.Max(20, workArea.Right - Width - 390), Math.Max(20, workArea.Bottom - Height - 208));

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 30,
            BackColor = Color.FromArgb(28, 32, 46),
            Padding = new Padding(10, 5, 10, 0)
        };
        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            Text = "🔵 DeepSeek · 🟢 GPT · 🟣 Antigravity 共享频道（反重力可通过 MCP 直接插话）",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 8.5f),
            AutoEllipsis = true
        };
        topBar.Controls.Add(_statusLabel);

        _chatBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(15, 17, 25),
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Microsoft YaHei UI", 9.5f),
            Padding = new Padding(8),
            DetectUrls = true
        };

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 82,
            BackColor = Color.FromArgb(24, 28, 40),
            Padding = new Padding(8, 6, 8, 6)
        };

        var inputRow = new Panel { Dock = DockStyle.Top, Height = 32 };
        _inputBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(34, 39, 56),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = "输入话题按回车发送，然后点 @GPT / @DeepSeek 或 🔥 圆桌讨论..."
        };
        _sendBtn = MakeBtn("发送", Color.FromArgb(71, 85, 105), 64);
        _sendBtn.Dock = DockStyle.Right;
        inputRow.Controls.Add(_inputBox);
        inputRow.Controls.Add(_sendBtn);

        var btnRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0)
        };

        _gptBtn = MakeBtn("🟢 @GPT 回复", Color.FromArgb(22, 163, 74), 108);
        _dsBtn = MakeBtn("🔵 @DeepSeek", Color.FromArgb(2, 132, 199), 112);
        _roundBtn = MakeBtn("🔥 圆桌互怼", Color.FromArgb(147, 51, 234), 104);
        _clearBtn = MakeBtn("清空", Color.FromArgb(51, 65, 85), 58);

        btnRow.Controls.AddRange(new Control[] { _gptBtn, _dsBtn, _roundBtn, _clearBtn });
        bottomPanel.Controls.Add(inputRow);
        bottomPanel.Controls.Add(btnRow);

        Controls.Add(_chatBox);
        Controls.Add(bottomPanel);
        Controls.Add(topBar);

        _sendBtn.Click += async (_, _) => await SendUserInputAsync();
        _inputBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                await SendUserInputAsync();
            }
        };

        _gptBtn.Click += async (_, _) => await TriggerSummonAsync("gpt");
        _dsBtn.Click += async (_, _) => await TriggerSummonAsync("deepseek");
        _roundBtn.Click += async (_, _) => await TriggerSummonAsync("roundtable");
        _clearBtn.Click += (_, _) =>
        {
            CrewChatBus.Clear();
            _chatBox.Clear();
            _lastRenderedId = 0;
        };

        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };

        CrewChatBus.MessagesChanged += () =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(RefreshMessages); } catch { }
        };

        RefreshMessages();
    }

    private static Button MakeBtn(string text, Color bg, int width) => new()
    {
        Text = text,
        Width = width,
        Height = 26,
        FlatStyle = FlatStyle.Flat,
        BackColor = bg,
        ForeColor = Color.White,
        Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
        Cursor = Cursors.Hand,
        Margin = new Padding(0, 0, 6, 0),
        FlatAppearance = { BorderSize = 0 }
    };

    private async Task SendUserInputAsync()
    {
        string text = _inputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        _inputBox.Clear();
        CrewChatBus.Post("User", text);

        // Smart @mention / /debate routing (inspired by ai-roundtable)
        string lower = text.ToLowerInvariant();
        if (lower.StartsWith("/debate") || lower.Contains("@all") || lower.Contains("@全体"))
        {
            await TriggerSummonAsync("roundtable");
        }
        else if (lower.Contains("@gpt") || lower.Contains("@codex"))
        {
            await TriggerSummonAsync("gpt");
        }
        else if (lower.Contains("@ds") || lower.Contains("@deepseek"))
        {
            await TriggerSummonAsync("deepseek");
        }
    }

    private async Task TriggerSummonAsync(string target)
    {
        // Auto-send any typed text first so user can type and click @GPT in one step!
        if (!string.IsNullOrWhiteSpace(_inputBox.Text))
        {
            string pending = _inputBox.Text.Trim();
            _inputBox.Clear();
            CrewChatBus.Post("User", pending);
        }

        SetButtonsEnabled(false);
        try
        {
            if (target == "gpt")
            {
                _statusLabel.Text = "🟢 正在呼叫本机真 GPT (Codex) 阅读群聊并回复...";
                var res = await Task.Run(() => CrewChatBus.SummonGptAsync());
                _statusLabel.Text = res.ok ? "✔ GPT 已回复（反重力可通过 MCP 同步阅读）" : $"⚠ {res.message}";
            }
            else if (target == "deepseek")
            {
                _statusLabel.Text = "🔵 正在呼叫本机真 DeepSeek 阅读群聊并回复...";
                var res = await Task.Run(() => CrewChatBus.SummonDeepSeekAsync());
                _statusLabel.Text = res.ok ? "✔ DeepSeek 已回复（反重力可通过 MCP 同步阅读）" : $"⚠ {res.message}";
            }
            else
            {
                _statusLabel.Text = "🔥 圆桌讨论进行中：DeepSeek 先发言 → GPT 接着接力...";
                await Task.Run(() => CrewChatBus.RunRoundtableAsync());
                _statusLabel.Text = "✔ 本轮圆桌结束！可继续追问或让 Antigravity 插话";
            }
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private void SetButtonsEnabled(bool enabled)
    {
        _gptBtn.Enabled = enabled;
        _dsBtn.Enabled = enabled;
        _roundBtn.Enabled = enabled;
    }

    public void RefreshMessages()
    {
        var msgs = CrewChatBus.GetMessages(80, _lastRenderedId);
        if (msgs.Count == 0)
        {
            if (_chatBox.TextLength == 0)
            {
                AppendStyled("系统", "欢迎来到 AI 三人圆桌群聊！在这里发言，不用再手动复制粘贴：\n• 点 🟢 @GPT 或 🔵 @DeepSeek 让它们直接看群聊记录接话\n• 反重力 (Antigravity) 可通过 MCP 工具 `crew_chat` 直接读写本群！\n", Color.FromArgb(148, 163, 184));
            }
            return;
        }

        foreach (var m in msgs)
        {
            var color = m.Sender switch
            {
                "DeepSeek" => Color.FromArgb(56, 189, 248),
                "GPT" => Color.FromArgb(74, 222, 128),
                "Antigravity" => Color.FromArgb(192, 132, 252),
                "User" => Color.FromArgb(250, 204, 21),
                _ => Color.FromArgb(203, 213, 225)
            };
            string badge = m.Sender switch
            {
                "DeepSeek" => "🔵 DeepSeek",
                "GPT" => "🟢 GPT",
                "Antigravity" => "🟣 Antigravity",
                "User" => "👤 我",
                _ => m.Sender
            };
            AppendStyled($"[{m.Time}] {badge}", m.Text, color);
            _lastRenderedId = m.Id;
        }
        _chatBox.ScrollToCaret();
    }

    private void AppendStyled(string header, string body, Color headerColor)
    {
        _chatBox.SelectionStart = _chatBox.TextLength;
        _chatBox.SelectionLength = 0;
        _chatBox.SelectionColor = headerColor;
        _chatBox.SelectionFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        _chatBox.AppendText(header + "\n");

        _chatBox.SelectionStart = _chatBox.TextLength;
        _chatBox.SelectionLength = 0;
        _chatBox.SelectionColor = Color.FromArgb(235, 240, 248);
        _chatBox.SelectionFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
        _chatBox.AppendText(body + "\n\n");
    }
}
