using System.Drawing.Drawing2D;
using GhostStage.Core;
using GhostStage.Native;

namespace GhostStage.UI;

/// <summary>
/// Non-activating 8-bit Pixel Art "AI Crew Desk" floating HUD.
/// Renders animated pixel characters for DeepSeek, GPT, and Antigravity side-by-side
/// with real-time progress bars driven by TaskProgressTracker.
/// </summary>
internal sealed class PixelCrewForm : Form
{
    private const int CompactHeight = 232;
    private const int ExpandedHeight = 570;

    private readonly System.Windows.Forms.Timer _animTimer;
    private int _frame;
    private bool _dragging;
    private Point _dragStartScreen;
    private Point _dragStartForm;
    private Rectangle _chatBtnRect;
    private Rectangle _refreshBtnRect;
    private bool _chatExpanded;

    // Integrated expandable chat & workspace selector drawer
    private readonly Panel _chatDrawer;
    private readonly ComboBox _workspaceCombo;
    private readonly Button _browseWsBtn;
    private readonly RichTextBox _chatBox;
    private readonly TextBox _inputBox;
    private readonly Button _sendBtn;
    private readonly Button _gptBtn;
    private readonly Button _executeBtn;
    private readonly Button _dsBtn;
    private readonly Button _roundBtn;
    private readonly Button _clearBtn;
    private readonly Label _chatStatus;
    private long _lastRenderedId;
    private bool _updatingCombo;
    private string _lastSpeaker = "Antigravity";

    // Point-to-point 8-bit Paper Airplane Relay State Machine:
    // Stage 0: Folding at sender -> Stage 1: Parabolic flight to receiver -> Stage 2: Receiver opens & reads letter!
    private enum PlaneStage { Folding, Flying, Opening }
    private sealed class PaperPlaneRelay
    {
        public int FromSlot;       // 0=DeepSeek, 1=GPT, 2=Antigravity
        public int ToSlot;
        public Color Color;
        public PlaneStage Stage;
        public int Tick;
        public float CurX;
        public float CurY;
        public readonly List<PointF> Trail = new();
    }
    private readonly List<PaperPlaneRelay> _relays = new();

    public bool IsChatExpanded => _chatExpanded;

    public PixelCrewForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(18, 20, 28);
        Size = new Size(496, CompactHeight);
        Opacity = 0.97;

        // Place neatly to the left of the bottom-right PiP preview window
        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(Math.Max(16, workArea.Right - Width - 390), workArea.Bottom - Height - 16);

        MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (_refreshBtnRect.Contains(e.Location))
            {
                AiQuotaMonitor.TriggerRefreshAsync(forceDeepSeek: true);
                Invalidate(new Rectangle(2, 2, Width - 4, 74));
                return;
            }
            if (_chatBtnRect.Contains(e.Location))
            {
                ToggleChatDrawer();
                return;
            }
            if (e.Y <= CompactHeight)
            {
                _dragging = true;
                _dragStartScreen = Cursor.Position;
                _dragStartForm = Location;
            }
        };
        MouseMove += (_, e) =>
        {
            if (!_dragging)
            {
                Cursor = (_chatBtnRect.Contains(e.Location) || _refreshBtnRect.Contains(e.Location))
                    ? Cursors.Hand
                    : Cursors.Default;
                return;
            }
            var cur = Cursor.Position;
            Location = new Point(_dragStartForm.X + (cur.X - _dragStartScreen.X), _dragStartForm.Y + (cur.Y - _dragStartScreen.Y));
        };
        MouseUp += (_, _) => _dragging = false;

        // --- Integrated Chat & Workspace Drawer (lives right inside the pixel console!) ---
        _chatDrawer = new Panel
        {
            Location = new Point(2, CompactHeight),
            Size = new Size(Width - 4, ExpandedHeight - CompactHeight - 2),
            BackColor = Color.FromArgb(15, 17, 25),
            Visible = false
        };

        var wsBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 32,
            BackColor = Color.FromArgb(26, 30, 44),
            Padding = new Padding(8, 4, 8, 4)
        };
        var wsLbl = new Label
        {
            Text = "📁 讨论项目:",
            AutoSize = true,
            Dock = DockStyle.Left,
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(0, 3, 6, 0)
        };
        _browseWsBtn = MakeChatBtn("📂", Color.FromArgb(51, 65, 85), 32);
        _browseWsBtn.Dock = DockStyle.Right;
        _browseWsBtn.Margin = new Padding(4, 0, 0, 0);
        _workspaceCombo = new ComboBox
        {
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(34, 39, 56),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 8.5f)
        };
        wsBar.Controls.Add(_workspaceCombo);
        wsBar.Controls.Add(_browseWsBtn);
        wsBar.Controls.Add(wsLbl);

        _chatStatus = new Label
        {
            Dock = DockStyle.Top,
            Height = 20,
            BackColor = Color.FromArgb(20, 24, 36),
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 7.8f),
            Padding = new Padding(8, 2, 8, 0),
            Text = "Proteus 作业用「交给 GPT 执行」，讨论用下方回复按钮",
            AutoEllipsis = true
        };

        _chatBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(15, 17, 25),
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Microsoft YaHei UI", 8.8f),
            DetectUrls = true
        };

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 93,
            BackColor = Color.FromArgb(24, 28, 40),
            Padding = new Padding(8, 5, 8, 5)
        };

        var inputRow = new Panel { Dock = DockStyle.Top, Height = 51 };
        _inputBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(34, 39, 56),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Microsoft YaHei UI", 8.8f),
            Multiline = true,
            AcceptsReturn = true,
            ScrollBars = ScrollBars.Vertical,
            PlaceholderText = "粘贴作业通知，或留空后点执行选文件"
        };
        _sendBtn = MakeChatBtn("发送", Color.FromArgb(71, 85, 105), 56);
        _sendBtn.Dock = DockStyle.Right;
        _executeBtn = MakeChatBtn("交给 GPT 执行", Color.FromArgb(4, 120, 87), 121);
        _executeBtn.Dock = DockStyle.Right;
        inputRow.Controls.Add(_inputBox);
        inputRow.Controls.Add(_sendBtn);
        inputRow.Controls.Add(_executeBtn);

        var btnRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 29,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 3, 0, 0)
        };
        _gptBtn = MakeChatBtn("🟢 @GPT 回复", Color.FromArgb(22, 163, 74), 96);
        _dsBtn = MakeChatBtn("🔵 @DeepSeek", Color.FromArgb(2, 132, 199), 104);
        _roundBtn = MakeChatBtn("🔥 圆桌互怼", Color.FromArgb(147, 51, 234), 96);
        _clearBtn = MakeChatBtn("清空", Color.FromArgb(51, 65, 85), 50);
        btnRow.Controls.AddRange(new Control[] { _gptBtn, _dsBtn, _roundBtn, _clearBtn });

        bottomPanel.Controls.Add(inputRow);
        bottomPanel.Controls.Add(btnRow);

        _chatDrawer.Controls.Add(_chatBox);
        _chatDrawer.Controls.Add(_chatStatus);
        _chatDrawer.Controls.Add(wsBar);
        _chatDrawer.Controls.Add(bottomPanel);
        Controls.Add(_chatDrawer);

        ReloadWorkspaces();
        _workspaceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingCombo) return;
            if (_workspaceCombo.SelectedItem is WorkspaceOption opt)
            {
                CrewChatBus.SetWorkspace(opt.Path);
                _chatStatus.Text = string.IsNullOrEmpty(opt.Path)
                    ? "✔ 已切换：通用闲聊模式（不绑定特定目录）"
                    : $"✔ 已锁定项目：{opt.Label}（GPT / DeepSeek / 反重力同步）";
            }
        };
        _browseWsBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "选择要让三个 AI 共同讨论的工作区目录" };
            if (dlg.ShowDialog() == DialogResult.OK && Directory.Exists(dlg.SelectedPath))
            {
                CrewChatBus.SetWorkspace(dlg.SelectedPath);
                ReloadWorkspaces();
            }
        };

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
        _executeBtn.Click += async (_, _) => await ExecuteAssignmentAsync();
        _dsBtn.Click += async (_, _) => await TriggerSummonAsync("deepseek");
        _roundBtn.Click += async (_, _) => await TriggerSummonAsync("roundtable");
        _clearBtn.Click += (_, _) =>
        {
            CrewChatBus.Clear();
            _chatBox.Clear();
            _lastRenderedId = 0;
        };

        CrewChatBus.MessagesChanged += () =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(RefreshChatMessages); } catch { }
        };
        CrewChatBus.WorkspaceChanged += () =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(ReloadWorkspaces); } catch { }
        };

        RefreshChatMessages();

        _animTimer = new System.Windows.Forms.Timer { Interval = 90 };
        _animTimer.Tick += (_, _) =>
        {
            _frame = (_frame + 1) % 8;
            StepPaperPlaneRelays();
            if (Visible) Invalidate(new Rectangle(0, 0, Width, CompactHeight));
        };
        _animTimer.Start();
    }

    private int SlotCenterX(int slotIdx)
    {
        int cardW = (Width - 28) / 3;
        return 10 + Math.Clamp(slotIdx, 0, 2) * (cardW + 4) + cardW / 2;
    }

    private static int SenderToSlot(string sender) => sender switch
    {
        "DeepSeek" => 0,
        "GPT" => 1,
        "Antigravity" => 2,
        _ => -1
    };

    private static Color SlotColor(int slot) => slot switch
    {
        0 => Color.FromArgb(56, 189, 248),
        1 => Color.FromArgb(74, 222, 128),
        2 => Color.FromArgb(192, 132, 252),
        _ => Color.FromArgb(250, 204, 21)
    };

    private int ResolveTargetSlot(int fromSlot, string text)
    {
        string lower = (text ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("@gpt") || lower.Contains("gpt") || lower.Contains("codex"))
            if (fromSlot != 1) return 1;
        if (lower.Contains("@ds") || lower.Contains("deepseek"))
            if (fromSlot != 0) return 0;
        if (lower.Contains("@antigravity") || lower.Contains("antigravity") || lower.Contains("反重力"))
            if (fromSlot != 2) return 2;

        int prevSlot = SenderToSlot(_lastSpeaker);
        if (prevSlot >= 0 && prevSlot != fromSlot) return prevSlot;
        return (fromSlot + 1) % 3;
    }

    private void LaunchPaperPlaneRelay(string sender, string text)
    {
        int fromSlot = SenderToSlot(sender);
        if (fromSlot < 0)
        {
            // User message: fly a golden plane directly into the target AI!
            int target = ResolveTargetSlot(-1, text);
            _relays.Add(new PaperPlaneRelay
            {
                FromSlot = target == 0 ? 2 : 0,
                ToSlot = target,
                Color = Color.FromArgb(250, 204, 21),
                Stage = PlaneStage.Flying,
                Tick = 0,
                CurX = SlotCenterX(target == 0 ? 2 : 0),
                CurY = 106f
            });
            return;
        }

        int toSlot = ResolveTargetSlot(fromSlot, text);
        _relays.Add(new PaperPlaneRelay
        {
            FromSlot = fromSlot,
            ToSlot = toSlot,
            Color = SlotColor(fromSlot),
            Stage = PlaneStage.Folding,
            Tick = 0,
            CurX = SlotCenterX(fromSlot),
            CurY = 106f
        });
        _lastSpeaker = sender;
    }

    private void StepPaperPlaneRelays()
    {
        for (int i = _relays.Count - 1; i >= 0; i--)
        {
            var r = _relays[i];
            r.Tick++;

            if (r.Stage == PlaneStage.Folding)
            {
                // 8 ticks (~0.72s) folding paper -> plane at sender's desk
                if (r.Tick >= 8)
                {
                    r.Stage = PlaneStage.Flying;
                    r.Tick = 0;
                    r.CurX = SlotCenterX(r.FromSlot);
                    r.CurY = 106f;
                }
            }
            else if (r.Stage == PlaneStage.Flying)
            {
                // 12 ticks (~1.08s) parabolic arc flight strictly inside the character zone (never overlaps top quota bar!)
                const int flyTicks = 12;
                float t = Math.Clamp(r.Tick / (float)flyTicks, 0f, 1f);
                float sx = SlotCenterX(r.FromSlot);
                float ex = SlotCenterX(r.ToSlot);
                r.CurX = sx + (ex - sx) * t;
                r.CurY = 108f - (float)Math.Sin(t * Math.PI) * 26f;
                r.Trail.Add(new PointF(r.CurX, r.CurY));
                if (r.Trail.Count > 10) r.Trail.RemoveAt(0);

                if (r.Tick >= flyTicks)
                {
                    r.Stage = PlaneStage.Opening;
                    r.Tick = 0;
                    r.Trail.Clear();
                }
            }
            else if (r.Stage == PlaneStage.Opening)
            {
                // 16 ticks (~1.44s) receiver catches, unfolds paper, and reads!
                if (r.Tick >= 16)
                    _relays.RemoveAt(i);
            }
        }
    }

    private sealed record WorkspaceOption(string Label, string Path)
    {
        public override string ToString() => Label;
    }

    private void ReloadWorkspaces()
    {
        _updatingCombo = true;
        try
        {
            _workspaceCombo.Items.Clear();
            var dirs = CrewChatBus.ListWorkspaces();
            int selIdx = 0;
            int idx = 0;
            foreach (var d in dirs)
            {
                string name = Path.GetFileName(d.TrimEnd('\\', '/'));
                _workspaceCombo.Items.Add(new WorkspaceOption($"{name}  ({d})", d));
                if (string.Equals(d, CrewChatBus.ActiveWorkspace, StringComparison.OrdinalIgnoreCase))
                    selIdx = idx;
                idx++;
            }
            _workspaceCombo.Items.Add(new WorkspaceOption("🌐 通用闲聊（不绑定项目目录）", ""));
            if (string.IsNullOrEmpty(CrewChatBus.ActiveWorkspace))
                selIdx = _workspaceCombo.Items.Count - 1;
            if (_workspaceCombo.Items.Count > 0)
                _workspaceCombo.SelectedIndex = Math.Clamp(selIdx, 0, _workspaceCombo.Items.Count - 1);
        }
        finally
        {
            _updatingCombo = false;
        }
    }

    public void ToggleChatDrawer()
    {
        _chatExpanded = !_chatExpanded;
        var workArea = Screen.FromControl(this).WorkingArea;
        if (_chatExpanded)
        {
            int delta = ExpandedHeight - CompactHeight;
            int newTop = Top;
            if (Top + ExpandedHeight > workArea.Bottom - 8)
                newTop = Math.Max(workArea.Top + 8, Top - delta);
            Location = new Point(Left, newTop);
            Height = ExpandedHeight;
            _chatDrawer.Visible = true;
            RefreshChatMessages();
            Activate();
            _inputBox.Focus();
        }
        else
        {
            _chatDrawer.Visible = false;
            Height = CompactHeight;
        }
        Invalidate();
    }

    private static Button MakeChatBtn(string text, Color bg, int width) => new()
    {
        Text = text,
        Width = width,
        Height = 24,
        FlatStyle = FlatStyle.Flat,
        BackColor = bg,
        ForeColor = Color.White,
        Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold),
        Cursor = Cursors.Hand,
        Margin = new Padding(0, 0, 5, 0),
        FlatAppearance = { BorderSize = 0 }
    };

    private async Task SendUserInputAsync()
    {
        string text = _inputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        _inputBox.Clear();
        CrewChatBus.Post("User", text);

        string lower = text.ToLowerInvariant();
        if (lower.StartsWith("/debate") || lower.Contains("@all") || lower.Contains("@全体"))
            await TriggerSummonAsync("roundtable");
        else if (lower.Contains("@gpt") || lower.Contains("@codex"))
            await TriggerSummonAsync("gpt");
        else if (lower.Contains("@ds") || lower.Contains("@deepseek"))
            await TriggerSummonAsync("deepseek");
    }

    private async Task TriggerSummonAsync(string target)
    {
        if (!string.IsNullOrWhiteSpace(_inputBox.Text))
        {
            string pending = _inputBox.Text.Trim();
            _inputBox.Clear();
            CrewChatBus.Post("User", pending);
        }

        _gptBtn.Enabled = _dsBtn.Enabled = _roundBtn.Enabled = false;
        try
        {
            if (target == "gpt")
            {
                _chatStatus.Text = "🟢 正在呼叫真 GPT (Codex) 阅读当前项目与群聊...";
                var res = await Task.Run(() => CrewChatBus.SummonGptAsync());
                _chatStatus.Text = res.ok ? "✔ GPT 已在群里回复" : $"⚠ {res.message}";
            }
            else if (target == "deepseek")
            {
                _chatStatus.Text = "🔵 正在呼叫真 DeepSeek 阅读当前项目与群聊...";
                var res = await Task.Run(() => CrewChatBus.SummonDeepSeekAsync());
                _chatStatus.Text = res.ok ? "✔ DeepSeek 已在群里回复" : $"⚠ {res.message}";
            }
            else
            {
                _chatStatus.Text = "🔥 圆桌辩论中：DeepSeek → GPT 依次围绕当前项目交锋...";
                await Task.Run(() => CrewChatBus.RunRoundtableAsync());
                _chatStatus.Text = "✔ 本轮圆桌结束！可继续追问或让反重力 MCP 插话";
            }
        }
        finally
        {
            _gptBtn.Enabled = _dsBtn.Enabled = _roundBtn.Enabled = true;
        }
    }

    private async Task ExecuteAssignmentAsync()
    {
        string notice = _inputBox.Text.Trim();
        string? noticePath = null;
        if (notice.Length == 0)
        {
            using var picker = new OpenFileDialog
            {
                Title = "选择 Proteus 作业通知",
                Filter = "作业通知 (*.docx;*.txt;*.md)|*.docx;*.txt;*.md",
                CheckFileExists = true,
                RestoreDirectory = true
            };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            noticePath = picker.FileName;
        }

        _executeBtn.Enabled = false;
        _executeBtn.Text = "GPT 执行中…";
        _chatStatus.Text = "正在提交后台作业，进度会回到圆桌。";
        _inputBox.Clear();
        try
        {
            var result = await Task.Run(() => CrewChatBus.ExecuteAssignmentAsync(notice, noticePath));
            if (IsDisposed) return;
            _chatStatus.Text = result.message;
            if (!result.ok && _inputBox.TextLength == 0) _inputBox.Text = notice;
        }
        finally
        {
            if (!IsDisposed)
            {
                _executeBtn.Text = "交给 GPT 执行";
                _executeBtn.Enabled = true;
            }
        }
    }

    private void RefreshChatMessages()
    {
        var msgs = CrewChatBus.GetMessages(80, _lastRenderedId);
        if (msgs.Count == 0)
        {
            if (_chatBox.TextLength == 0)
                AppendStyled("系统", "发 Proteus 作业时，把通知粘贴到输入框后点「交给 GPT 执行」。讨论可用 @GPT 回复或 @DeepSeek。", Color.FromArgb(148, 163, 184));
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
            if (_lastRenderedId > 0) LaunchPaperPlaneRelay(m.Sender, m.Text);
            _lastRenderedId = m.Id;
        }
        _chatBox.ScrollToCaret();
    }

    private void AppendStyled(string header, string body, Color headerColor)
    {
        _chatBox.SelectionStart = _chatBox.TextLength;
        _chatBox.SelectionLength = 0;
        _chatBox.SelectionColor = headerColor;
        _chatBox.SelectionFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
        _chatBox.AppendText(header + "\n");

        _chatBox.SelectionStart = _chatBox.TextLength;
        _chatBox.SelectionLength = 0;
        _chatBox.SelectionColor = Color.FromArgb(235, 240, 248);
        _chatBox.SelectionFont = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular);
        _chatBox.AppendText(body + "\n\n");
    }

    protected override bool ShowWithoutActivation => !_chatExpanded;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        // Outer retro pixel border
        using var borderPen = new Pen(Color.FromArgb(71, 85, 105), 2);
        g.DrawRectangle(borderPen, 1, 1, Width - 2, Height - 2);

        // Header bar
        using var hdrBrush = new SolidBrush(Color.FromArgb(28, 32, 46));
        g.FillRectangle(hdrBrush, 2, 2, Width - 4, 26);

        using var hdrFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
        using var whiteBrush = new SolidBrush(Color.FromArgb(230, 236, 248));
        using var dimBrush = new SolidBrush(Color.FromArgb(148, 163, 184));
        g.DrawString("GhostStage · AI 像素打工小队 (0 抢鼠标)", hdrFont, whiteBrush, 10, 6);

        // Compact clickable "🔄" quota-refresh button right next to the "💬 群聊" pill
        _refreshBtnRect = new Rectangle(Width - 110, 4, 24, 20);
        using var refreshBrush = new SolidBrush(Color.FromArgb(45, 52, 72));
        using var refreshPen = new Pen(Color.FromArgb(71, 85, 105), 1);
        g.FillRectangle(refreshBrush, _refreshBtnRect);
        g.DrawRectangle(refreshPen, _refreshBtnRect);
        using var btnFont = new Font("Microsoft YaHei UI", 7.8f, FontStyle.Bold);
        using var refreshSf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("🔄", btnFont, Brushes.White, _refreshBtnRect, refreshSf);

        // Clickable "💬 群聊 / ▲ 收起" pill button on the top-right header
        _chatBtnRect = new Rectangle(Width - 82, 4, 74, 20);
        using var pillBrush = new SolidBrush(_chatExpanded ? Color.FromArgb(71, 85, 105) : Color.FromArgb(99, 102, 241));
        g.FillRectangle(pillBrush, _chatBtnRect);
        g.DrawString(_chatExpanded ? "▲ 收起" : "💬 群聊", btnFont, Brushes.White, _chatBtnRect.X + 12, _chatBtnRect.Y + 2);

        // Resolve 3 crew slots + real live quota/balance gauges above each character!
        var quota = AiQuotaMonitor.GetSnapshot(triggerBackgroundRefresh: true);
        var active = TaskProgressTracker.ListActive();
        var slots = new[]
        {
            ResolveSlot(active, "DeepSeek", "写 Word 文档", Color.FromArgb(56, 189, 248), "deepseek"),
            ResolveSlot(active, "GPT", "生成报表 & PDF", Color.FromArgb(34, 197, 94), "gpt"),
            ResolveSlot(active, "Antigravity", "后台切水果", Color.FromArgb(168, 85, 247), "antigravity")
        };
        var quotas = new[] { quota.DeepSeek, quota.Gpt, quota.Antigravity };

        int cardW = (Width - 28) / 3;
        int startX = 10;
        int quotaY = 32;
        int topY = 80;

        for (int i = 0; i < 3; i++)
        {
            var s = slots[i];
            int cx = startX + i * (cardW + 4);
            DrawQuotaPill(g, cx, quotaY, cardW, 38, quotas[i], s.Accent);
            DrawCrewCard(g, cx, topY, cardW, CompactHeight - topY - 10, s);

            // Folding paper-plane thinking animation right above the active AI's head!
            bool isThinking = s.State == "running"
                || (s.Role == "gpt" && CrewChatBus.IsGptBusy)
                || (s.Role == "deepseek" && CrewChatBus.IsDeepSeekBusy);
            if (isThinking)
            {
                DrawFoldingPaperBadge(g, cx + cardW - 34, topY + 6, s.Accent, _frame);
            }
        }

        // Render interactive point-to-point Paper Airplane Relays (Fold -> Fly -> Open & Read!)
        foreach (var r in _relays)
        {
            DrawPaperPlaneRelay(g, r);
        }
    }

    private static void DrawQuotaPill(Graphics g, int x, int y, int w, int h, AiQuotaInfo q, Color accent)
    {
        Color gaugeColor = q.Level switch
        {
            "critical" => Color.FromArgb(239, 68, 68),
            "low" => Color.FromArgb(249, 115, 22),
            "mid" => Color.FromArgb(234, 179, 8),
            _ => accent
        };

        using var bg = new SolidBrush(Color.FromArgb(24, 28, 42));
        using var pen = new Pen(Color.FromArgb(55, 65, 90), 1);
        g.FillRectangle(bg, x, y, w, h);
        g.DrawRectangle(pen, x, y, w, h);

        using var valFont = new Font("Microsoft YaHei UI", 7.4f, FontStyle.Bold);
        using var pctFont = new Font("Microsoft YaHei UI", 6.8f, FontStyle.Bold);
        using var tagFont = new Font("Microsoft YaHei UI", 6.8f);
        using var valBrush = new SolidBrush(gaugeColor);
        using var tagBrush = new SolidBrush(Color.FromArgb(203, 213, 225));

        using var valSf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        using var pctSf = new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap };
        using var tagSf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        // Row 1: bold ValueText on left + compact FuelPercent% badge on right
        g.DrawString(q.ValueText, valFont, valBrush, new RectangleF(x + 5, y + 2, w - 44, 14), valSf);
        g.DrawString($"{q.FuelPercent}%", pctFont, valBrush, new RectangleF(x + w - 40, y + 2, 35, 14), pctSf);

        // Row 2: full-width HumorTag (countdown + emoji) with zero collision
        g.DrawString(q.HumorTag, tagFont, tagBrush, new RectangleF(x + 5, y + 16, w - 10, 14), tagSf);

        // Mini pixel fuel bar at bottom of quota pill
        int barX = x + 5, barY = y + h - 6, barW = w - 10, barH = 4;
        using var track = new SolidBrush(Color.FromArgb(15, 18, 28));
        using var fill = new SolidBrush(gaugeColor);
        g.FillRectangle(track, barX, barY, barW, barH);
        int fw = Math.Clamp((int)(barW * (q.FuelPercent / 100.0)), 2, barW);
        g.FillRectangle(fill, barX, barY, fw, barH);
    }

    private void DrawPaperPlaneRelay(Graphics g, PaperPlaneRelay r)
    {
        using var tinyFont = new Font("Microsoft YaHei UI", 7.2f, FontStyle.Bold);
        if (r.Stage == PlaneStage.Folding)
        {
            int sx = SlotCenterX(r.FromSlot) - 12;
            DrawFoldingPaperBadge(g, sx, 96, r.Color, r.Tick);
            using var b = new SolidBrush(r.Color);
            g.DrawString("折飞机...", tinyFont, b, sx - 10, 82);
        }
        else if (r.Stage == PlaneStage.Flying)
        {
            // Dotted parabolic pixel contrail
            for (int i = 0; i < r.Trail.Count; i++)
            {
                int alpha = Math.Clamp(45 + i * 22, 45, 230);
                using var tb = new SolidBrush(Color.FromArgb(alpha, r.Color));
                g.FillRectangle(tb, r.Trail[i].X - 2, r.Trail[i].Y - 1, 4, 3);
            }

            float dir = r.ToSlot >= r.FromSlot ? 1f : -1f;
            PointF nose = new(r.CurX + 13 * dir, r.CurY - 1);
            PointF topWing = new(r.CurX - 10 * dir, r.CurY - 7);
            PointF botWing = new(r.CurX - 8 * dir, r.CurY + 6);
            PointF crease = new(r.CurX - 5 * dir, r.CurY + 1);

            using var wingBrush = new SolidBrush(Color.FromArgb(248, 250, 252));
            using var shadeBrush = new SolidBrush(r.Color);
            g.FillPolygon(wingBrush, new[] { nose, topWing, crease });
            g.FillPolygon(shadeBrush, new[] { nose, crease, botWing });
        }
        else if (r.Stage == PlaneStage.Opening)
        {
            // Receiver catches the plane, unfolds it into an open letter, and reads it (strictly below quota bar!)
            int rx = SlotCenterX(r.ToSlot) - 12;
            int ry = 96;
            using var paper = new SolidBrush(Color.FromArgb(248, 250, 252));
            using var ink = new SolidBrush(Color.FromArgb(71, 85, 105));
            using var accent = new SolidBrush(r.Color);

            if (r.Tick < 5)
            {
                // Unfolding wings
                g.FillPolygon(paper, new[] { new Point(rx, ry + 10), new Point(rx + 22, ry + 2), new Point(rx + 18, ry + 16) });
                g.FillPolygon(accent, new[] { new Point(rx + 8, ry + 10), new Point(rx + 22, ry + 2), new Point(rx + 18, ry + 16) });
                g.DrawString("接住!", tinyFont, accent, rx - 4, ry - 12);
            }
            else
            {
                // Open unfolded letter with animated pixel text lines being read!
                g.FillRectangle(paper, rx, ry + 1, 22, 16);
                g.FillRectangle(accent, rx, ry + 1, 22, 3);
                g.FillRectangle(ink, rx + 3, ry + 6, 15, 2);
                g.FillRectangle(ink, rx + 3, ry + 10, (r.Tick % 6 < 3) ? 12 : 16, 2);
                g.FillRectangle(ink, rx + 3, ry + 14, 9, 2);
                g.DrawString("👀 看信中", tinyFont, accent, rx - 12, ry - 12);
            }
        }
    }

    private static void DrawFoldingPaperBadge(Graphics g, int x, int y, Color accent, int frame)
    {
        // 4-step 8-bit paper-folding -> folded paper airplane cycle!
        int step = (frame / 2) % 4;
        using var paper = new SolidBrush(Color.FromArgb(241, 245, 249));
        using var fold = new SolidBrush(accent);
        if (step == 0)
        {
            // Flat square paper sheet
            g.FillRectangle(paper, x + 4, y + 2, 16, 14);
            g.FillRectangle(fold, x + 10, y + 2, 2, 14);
        }
        else if (step == 1)
        {
            // Corner folded in
            g.FillRectangle(paper, x + 4, y + 4, 16, 12);
            g.FillPolygon(fold, new[] { new Point(x + 4, y + 4), new Point(x + 12, y), new Point(x + 20, y + 4) });
        }
        else if (step == 2)
        {
            // Narrow folded dart
            g.FillPolygon(paper, new[] { new Point(x + 2, y + 12), new Point(x + 22, y + 6), new Point(x + 8, y + 16) });
            g.FillPolygon(fold, new[] { new Point(x + 8, y + 16), new Point(x + 22, y + 6), new Point(x + 12, y + 14) });
        }
        else
        {
            // Ready-to-launch tilted paper plane with sparkle!
            g.FillPolygon(paper, new[] { new Point(x + 2, y + 10), new Point(x + 24, y + 2), new Point(x + 10, y + 15) });
            g.FillPolygon(fold, new[] { new Point(x + 10, y + 15), new Point(x + 24, y + 2), new Point(x + 14, y + 12) });
            g.FillRectangle(Brushes.Yellow, x + 22, y - 1, 3, 3);
        }
    }

    private sealed record CrewSlot(string Name, string Subtitle, Color Accent, string Role, int Percent, string State, string StatusText);

    private static CrewSlot ResolveSlot(List<BackgroundTaskInfo> active, string name, string defaultSub, Color accent, string role)
    {
        var match = active.FirstOrDefault(t =>
            t.Engine.Contains(role, StringComparison.OrdinalIgnoreCase) ||
            t.Title.Contains(name, StringComparison.OrdinalIgnoreCase) ||
            (role == "gpt" && (t.Engine.Contains("codex", StringComparison.OrdinalIgnoreCase) || t.Title.Contains("PDF", StringComparison.OrdinalIgnoreCase))) ||
            (role == "antigravity" && (t.Title.Contains("反重力") || t.Title.Contains("水果"))));

        if (match is null)
            return new(name, defaultSub, accent, role, 0, "idle", "待命");

        return new(name, match.Title, accent, role, match.Percent, match.State, match.StatusText);
    }

    private void DrawCrewCard(Graphics g, int x, int y, int w, int h, CrewSlot slot)
    {
        using var cardBg = new SolidBrush(Color.FromArgb(24, 28, 38));
        using var cardBorder = new Pen(slot.State == "running" ? slot.Accent : Color.FromArgb(51, 65, 85), 1);
        g.FillRectangle(cardBg, x, y, w, h);
        g.DrawRectangle(cardBorder, x, y, w, h);

        // Draw 16x16 pixel art character scaled 3x -> 48x48 centered
        int spriteSize = 48;
        int sx = x + (w - spriteSize) / 2;
        int sy = y + 8;
        DrawPixelCharacter(g, sx, sy, 3, slot.Role, slot.Accent, slot.State, _frame);

        // Name + status
        using var nameFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
        using var subFont = new Font("Microsoft YaHei UI", 7.5f);
        using var accentBrush = new SolidBrush(slot.Accent);
        using var textBrush = new SolidBrush(Color.FromArgb(220, 228, 240));
        using var subBrush = new SolidBrush(Color.FromArgb(156, 163, 175));

        var centerFmt = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(slot.Name, nameFont, accentBrush, new RectangleF(x + 4, sy + spriteSize + 4, w - 8, 18), centerFmt);

        string statusLine = slot.State == "done" ? "✔ 已完成!" : slot.StatusText;
        g.DrawString(statusLine, subFont, slot.State == "done" ? Brushes.LightGreen : subBrush, new RectangleF(x + 4, sy + spriteSize + 22, w - 8, 16), centerFmt);

        // Pixel progress bar
        int barX = x + 10;
        int barY = y + h - 26;
        int barW = w - 20;
        int barH = 10;
        using var trackBg = new SolidBrush(Color.FromArgb(40, 46, 60));
        g.FillRectangle(trackBg, barX, barY, barW, barH);

        int fillW = Math.Clamp((int)(barW * (slot.Percent / 100.0)), 0, barW);
        if (fillW > 0)
        {
            using var fillBrush = new SolidBrush(slot.State == "done" ? Color.FromArgb(34, 197, 94) : slot.Accent);
            g.FillRectangle(fillBrush, barX, barY, fillW, barH);
        }

        g.DrawString($"{slot.Percent}%", subFont, textBrush, new RectangleF(x + 4, barY + 11, w - 8, 14), centerFmt);
    }

    /// <summary>
    /// Hand-crafted 16x16 pixel art sprites drawn with crisp rectangles (zero external assets).
    /// Animates typing hands, ninja sword slash, or victory cheer depending on state and frame.
    /// </summary>
    private static void DrawPixelCharacter(Graphics g, int ox, int oy, int p, string role, Color outfit, string state, int frame)
    {
        void Px(int gx, int gy, Color c, int gw = 1, int gh = 1)
        {
            using var b = new SolidBrush(c);
            g.FillRectangle(b, ox + gx * p, oy + gy * p, gw * p, gh * p);
        }

        Color skin = Color.FromArgb(255, 219, 172);
        Color hair = role switch
        {
            "deepseek" => Color.FromArgb(30, 64, 175),
            "gpt" => Color.FromArgb(20, 83, 45),
            "antigravity" => Color.FromArgb(88, 28, 135),
            _ => Color.FromArgb(55, 65, 81)
        };
        Color eye = Color.FromArgb(15, 23, 42);
        Color desk = Color.FromArgb(71, 85, 105);

        int bob = (state == "running" && frame % 2 == 1) ? 1 : (state == "done" && frame % 2 == 1 ? -1 : 0);

        // Hair / Hood / Ninja headband
        Px(5, 1 + bob, hair, 6, 2);
        Px(4, 2 + bob, hair, 8, 2);
        if (role == "antigravity")
        {
            // Ninja headband & flowing tail
            Px(4, 3 + bob, Color.FromArgb(236, 72, 153), 8, 1);
            Px(12, 3 + bob + (frame % 2), Color.FromArgb(236, 72, 153), 2, 1);
        }

        // Face
        Px(5, 4 + bob, skin, 6, 4);
        // Eyes (blink on frame 3 when idle)
        if (!(state == "idle" && frame == 3))
        {
            Px(6, 5 + bob, eye, 1, 1);
            Px(9, 5 + bob, eye, 1, 1);
        }
        // Smile when done
        if (state == "done")
            Px(7, 7 + bob, Color.FromArgb(220, 38, 38), 2, 1);

        // Body / Outfit
        Px(4, 8 + bob, outfit, 8, 4);
        // Emblem pixel on chest
        Px(7, 9 + bob, Color.White, 2, 1);

        if (state == "done")
        {
            // Arms raised in victory + green sparkle!
            Px(3, 6 + bob, outfit, 1, 3);
            Px(12, 6 + bob, outfit, 1, 3);
            Px(3, 5 + bob, skin, 1, 1);
            Px(12, 5 + bob, skin, 1, 1);
            if (frame % 2 == 0)
            {
                Px(1, 2, Color.FromArgb(250, 204, 21), 1, 1);
                Px(14, 2, Color.FromArgb(74, 222, 128), 1, 1);
            }
        }
        else if (role == "antigravity" && state == "running")
        {
            // Ninja slashing white katana blade!
            Px(3, 9 + bob, outfit, 1, 2);
            Px(12, 8 + bob, outfit, 2, 2);
            Color blade = Color.FromArgb(248, 250, 252);
            if (frame % 2 == 0)
            {
                Px(13, 6, blade, 1, 2);
                Px(14, 4, blade, 1, 2);
                Px(15, 2, Color.FromArgb(56, 189, 248), 1, 2);
            }
            else
            {
                Px(13, 9, blade, 2, 1);
                Px(14, 10, Color.FromArgb(56, 189, 248), 2, 1);
            }
        }
        else
        {
            // Typing arms animated on mini desk/laptop
            int leftY = (state == "running" && frame % 2 == 0) ? 10 : 11;
            int rightY = (state == "running" && frame % 2 == 1) ? 10 : 11;
            Px(3, leftY, skin, 2, 1);
            Px(11, rightY, skin, 2, 1);

            // Mini desk + glowing laptop screen
            Px(2, 12, desk, 12, 2);
            Px(5, 11, Color.FromArgb(148, 163, 184), 6, 1);
            if (state == "running")
            {
                // Tiny cyan typing sparks above laptop
                Px(6 + (frame % 4), 10, Color.FromArgb(250, 204, 21), 1, 1);
            }
        }

        // Legs / base
        Px(5, 14, Color.FromArgb(30, 41, 59), 2, 2);
        Px(9, 14, Color.FromArgb(30, 41, 59), 2, 2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
