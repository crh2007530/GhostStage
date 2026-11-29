using GhostStage.Core;
using GhostStage.Engines;

namespace GhostStage.UI;

/// <summary>
/// Clean dark-themed control center for GhostStage v3.3:
/// live AI background audit log, FileTimeMachine 1-click restore, Panic Stop, AutoStart, and CDP launcher.
/// </summary>
internal sealed class ControlPanelForm : Form
{
    private readonly StageManager _stage;
    private readonly Action _onPanicToggle;
    private readonly Func<Task> _onLaunchCdp;

    private readonly Label _statsLabel;
    private readonly Button _panicBtn;
    private readonly CheckBox _firewallChk;
    private readonly CheckBox _autoStartChk;
    private readonly ListView _logList;
    private readonly ListView _backupList;
    private readonly ListView _aiList;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    public ControlPanelForm(StageManager stage, Action onPanicToggle, Func<Task> onLaunchCdp)
    {
        _stage = stage;
        _onPanicToggle = onPanicToggle;
        _onLaunchCdp = onLaunchCdp;

        Text = "GhostStage v3.3 · 跨代零抢鼠标控制中心";
        Size = new Size(760, 500);
        MinimumSize = new Size(640, 400);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 26, 32);
        ForeColor = Color.FromArgb(232, 236, 245);
        Font = new Font("Microsoft YaHei UI", 9f);
        Icon = SystemIcons.Shield;

        // Top bar
        var topPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 56,
            BackColor = Color.FromArgb(32, 35, 44),
            Padding = new Padding(14, 10, 14, 10)
        };

        _panicBtn = new Button
        {
            Text = "紧急急停 (Ctrl+Alt+Esc)",
            Dock = DockStyle.Right,
            Width = 175,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(220, 38, 38),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _panicBtn.FlatAppearance.BorderSize = 0;
        _panicBtn.Click += (_, _) => { _onPanicToggle(); RefreshUi(); };

        _statsLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(220, 230, 245)
        };

        topPanel.Controls.Add(_statsLabel);
        topPanel.Controls.Add(_panicBtn);

        // Quick action toolbar
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 44,
            BackColor = Color.FromArgb(28, 30, 38),
            Padding = new Padding(12, 7, 12, 6),
            WrapContents = false
        };

        var cdpBtn = MakeBtn("启动 CDP 浏览器", Color.FromArgb(37, 99, 235), 130);
        cdpBtn.Click += async (_, _) =>
        {
            cdpBtn.Enabled = false;
            try { await _onLaunchCdp(); }
            finally { cdpBtn.Enabled = true; RefreshUi(); }
        };

        var recallBtn = MakeBtn("全部召回主屏", Color.FromArgb(71, 85, 105), 115);
        recallBtn.Click += (_, _) => { _stage.RecallAll(); RefreshUi(); };

        _firewallChk = new CheckBox
        {
            Text = "焦点防火墙",
            AutoSize = true,
            Checked = _stage.FirewallEnabled,
            ForeColor = Color.FromArgb(220, 226, 238),
            Margin = new Padding(14, 6, 8, 0)
        };
        _firewallChk.CheckedChanged += (_, _) => _stage.FirewallEnabled = _firewallChk.Checked;

        _autoStartChk = new CheckBox
        {
            Text = "开机自启",
            AutoSize = true,
            Checked = AutoStartManager.IsEnabled(),
            ForeColor = Color.FromArgb(220, 226, 238),
            Margin = new Padding(8, 6, 8, 0)
        };
        _autoStartChk.CheckedChanged += (_, _) => AutoStartManager.SetEnabled(_autoStartChk.Checked);

        bar.Controls.Add(cdpBtn);
        bar.Controls.Add(recallBtn);
        bar.Controls.Add(_firewallChk);
        bar.Controls.Add(_autoStartChk);

        // Tabs: Live Audit Log + File Time Machine
        var tabs = new TabControl { Dock = DockStyle.Fill };

        var logTab = new TabPage("实时操作审计日志") { BackColor = Color.FromArgb(24, 26, 32) };
        _logList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            BackColor = Color.FromArgb(20, 22, 28),
            ForeColor = Color.FromArgb(226, 232, 240),
            BorderStyle = BorderStyle.None
        };
        _logList.Columns.Add("时间", 72);
        _logList.Columns.Add("引擎", 90);
        _logList.Columns.Add("动作", 115);
        _logList.Columns.Add("状态", 52);
        _logList.Columns.Add("详情", 380);
        logTab.Controls.Add(_logList);

        var backupTab = new TabPage("文件时光机（后悔药）") { BackColor = Color.FromArgb(24, 26, 32) };
        var backupFooter = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(10, 6, 10, 6) };
        var restoreBtn = MakeBtn("一键还原选中的原文件", Color.FromArgb(16, 185, 129), 170);
        restoreBtn.Dock = DockStyle.Right;
        restoreBtn.Click += (_, _) =>
        {
            string? id = _backupList?.SelectedItems.Count > 0 ? _backupList.SelectedItems[0]?.Tag as string : null;
            var r = FileTimeMachine.Restore(id);
            ActivityLog.Record("TimeMachine", "restore", r.ok, r.message);
            MessageBox.Show(r.message, "GhostStage 文件时光机", MessageBoxButtons.OK, r.ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            RefreshUi();
        };
        backupFooter.Controls.Add(restoreBtn);

        _backupList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            BackColor = Color.FromArgb(20, 22, 28),
            ForeColor = Color.FromArgb(226, 232, 240),
            BorderStyle = BorderStyle.None
        };
        _backupList.Columns.Add("备份时间", 145);
        _backupList.Columns.Add("原文件路径", 410);
        _backupList.Columns.Add("大小(KB)", 80);
        backupTab.Controls.Add(_backupList);
        backupTab.Controls.Add(backupFooter);

        var aiTab = new TabPage("一键赋能本机 AI") { BackColor = Color.FromArgb(24, 26, 32) };
        var aiFooter = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(10, 6, 10, 6) };
        var connectAllBtn = MakeBtn("一键接入全部已装 AI", Color.FromArgb(37, 99, 235), 165);
        connectAllBtn.Dock = DockStyle.Right;
        connectAllBtn.Click += (_, _) =>
        {
            var msgs = new List<string>();
            foreach (var c in AiClientScanner.Scan().Where(x => x.Installed && !x.Connected))
            {
                var r = AiClientScanner.ConnectClient(c.Id);
                msgs.Add(r.message);
            }
            MessageBox.Show(msgs.Count > 0 ? string.Join("\n", msgs) : "所有已安装的 AI 客户端均已接入 GhostStage！",
                "GhostStage 一键赋能", MessageBoxButtons.OK, MessageBoxIcon.Information);
            RefreshUi();
        };
        aiFooter.Controls.Add(connectAllBtn);

        _aiList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            BackColor = Color.FromArgb(20, 22, 28),
            ForeColor = Color.FromArgb(226, 232, 240),
            BorderStyle = BorderStyle.None
        };
        _aiList.Columns.Add("AI 客户端", 170);
        _aiList.Columns.Add("安装状态", 85);
        _aiList.Columns.Add("接入状态", 95);
        _aiList.Columns.Add("配置文件路径", 360);
        aiTab.Controls.Add(_aiList);
        aiTab.Controls.Add(aiFooter);

        tabs.TabPages.Add(logTab);
        tabs.TabPages.Add(backupTab);
        tabs.TabPages.Add(aiTab);

        var statusPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 26,
            BackColor = Color.FromArgb(20, 22, 28),
            Padding = new Padding(12, 0, 12, 0)
        };
        var securityHintLabel = new Label
        {
            Dock = DockStyle.Fill,
            Text = @"🔒 本机鉴权: Bearer Token (%LocalAppData%\GhostStage\auth.token)  ·  📱 手机远程 PWA: 默认关闭（托盘按需开启）",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 8f),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        statusPanel.Controls.Add(securityHintLabel);

        Controls.Add(tabs);
        Controls.Add(statusPanel);
        Controls.Add(bar);
        Controls.Add(topPanel);

        FormClosing += (_, e) =>
        {
            // Hide instead of disposing so tray can reopen cleanly
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => { if (Visible) RefreshUi(); };
        _refreshTimer.Start();

        RefreshUi();
    }

    private static Button MakeBtn(string text, Color bg, int width)
    {
        var b = new Button
        {
            Text = text,
            Width = width,
            Height = 28,
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0)
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    public void RefreshUi()
    {
        int staged = _stage.ListStagedWindows().Count;
        string modeTag = _stage.HasSecondaryMonitor ? $"副屏模式 ({_stage.MonitorCount}屏)" : "隐形区模式";
        _statsLabel.Text = _stage.PanicLocked
            ? "⚠ 已触发紧急急停锁定（所有后台写入已暂停）"
            : $"GhostStage v3.3 · {modeTag} · 托管 {staged} 窗 · 拦截 {_stage.TotalBlockedFocusSteals} 次";

        _panicBtn.Text = _stage.PanicLocked ? "解除急停锁定" : "紧急急停 (Ctrl+Alt+Esc)";
        _panicBtn.BackColor = _stage.PanicLocked ? Color.FromArgb(22, 163, 74) : Color.FromArgb(220, 38, 38);

        var logs = ActivityLog.Snapshot(60);
        _logList.BeginUpdate();
        _logList.Items.Clear();
        foreach (var l in logs)
        {
            var item = new ListViewItem(l.Time);
            item.SubItems.Add(l.Engine);
            item.SubItems.Add(l.Action);
            item.SubItems.Add(l.Ok ? "OK" : "FAIL");
            item.SubItems.Add(l.Detail);
            if (!l.Ok) item.ForeColor = Color.FromArgb(248, 113, 113);
            _logList.Items.Add(item);
        }
        _logList.EndUpdate();

        var backups = FileTimeMachine.ListBackups();
        if (_backupList.Items.Count != backups.Count)
        {
            _backupList.BeginUpdate();
            _backupList.Items.Clear();
            foreach (var b in backups)
            {
                var item = new ListViewItem(b.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")) { Tag = b.BackupId };
                item.SubItems.Add(b.OriginalPath);
                item.SubItems.Add($"{Math.Max(1, b.SizeBytes / 1024)}");
                _backupList.Items.Add(item);
            }
            _backupList.EndUpdate();
        }

        if (_aiList.Items.Count == 0)
        {
            _aiList.BeginUpdate();
            _aiList.Items.Clear();
            foreach (var c in AiClientScanner.Scan())
            {
                var item = new ListViewItem(c.DisplayName);
                item.SubItems.Add(c.Installed ? "已安装" : "未安装");
                item.SubItems.Add(c.Connected ? "已接入" : (c.Installed ? "待接入" : "-"));
                item.SubItems.Add(c.ConfigPath);
                if (c.Connected) item.ForeColor = Color.FromArgb(74, 222, 128);
                _aiList.Items.Add(item);
            }
            _aiList.EndUpdate();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
