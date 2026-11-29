namespace GhostStage.UI;

/// <summary>
/// Sleek dark-mode pairing dialog for GhostStage Mobile Remote (LAN / Public 5G HTTPS / Tailscale).
/// Displays the active pairing URL, 1-click copy button, and Android app pairing instructions
/// with zero external NuGet dependencies.
/// </summary>
internal sealed class MobileQrForm : Form
{
    private readonly string _url;
    private readonly Button _copyBtn;
    private readonly Label _statusLabel;

    public MobileQrForm(string modeTitle, string url, string? subtitle = null)
    {
        _url = url;

        Text = "GhostStage · 手机远程配对中心";
        Size = new Size(560, 400);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(24, 26, 32);
        ForeColor = Color.FromArgb(232, 236, 245);
        Font = new Font("Microsoft YaHei UI", 9f);
        Icon = SystemIcons.Shield;

        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 64,
            BackColor = Color.FromArgb(32, 35, 44),
            Padding = new Padding(16, 10, 16, 10)
        };

        var titleLbl = new Label
        {
            Text = modeTitle,
            Dock = DockStyle.Top,
            Height = 26,
            Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold),
            ForeColor = Color.FromArgb(96, 165, 250)
        };

        var subLbl = new Label
        {
            Text = string.IsNullOrWhiteSpace(subtitle)
                ? "已启用独立作用域手机 Bearer 密钥（与桌面端隔离）。"
                : subtitle,
            Dock = DockStyle.Bottom,
            Height = 20,
            Font = new Font("Microsoft YaHei UI", 8.5f),
            ForeColor = Color.FromArgb(148, 163, 184)
        };

        headerPanel.Controls.Add(subLbl);
        headerPanel.Controls.Add(titleLbl);

        var bodyPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 12)
        };

        var urlCaption = new Label
        {
            Text = "专属配对链接（含 #token 密钥片段）：",
            Location = new Point(16, 12),
            Size = new Size(510, 20),
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(226, 232, 240)
        };

        var urlBox = new TextBox
        {
            Text = url,
            Location = new Point(16, 36),
            Size = new Size(510, 62),
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            BackColor = Color.FromArgb(15, 17, 25),
            ForeColor = Color.FromArgb(74, 222, 128),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f)
        };
        urlBox.Click += (_, _) => urlBox.SelectAll();

        _copyBtn = new Button
        {
            Text = "📋 一键复制配对链接",
            Location = new Point(16, 108),
            Size = new Size(190, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(37, 99, 235),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _copyBtn.FlatAppearance.BorderSize = 0;
        _copyBtn.Click += (_, _) => CopyUrlToClipboard();

        _statusLabel = new Label
        {
            Text = "提示：链接已自动复制到剪贴板。",
            Location = new Point(216, 115),
            Size = new Size(310, 22),
            ForeColor = Color.FromArgb(74, 222, 128),
            Font = new Font("Microsoft YaHei UI", 8.5f)
        };

        var guideBox = new GroupBox
        {
            Text = " 📱 GhostStage Android App 配对指南 ",
            Location = new Point(16, 154),
            Size = new Size(510, 126),
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
        };

        var guideText = new Label
        {
            Text =
                "1. 打开手机上的 GhostStage Android App，点击顶部「⚙️ 线路设置」；\n" +
                "2. 将上方链接粘贴到「一键智能粘贴配对」输入框并确认；\n" +
                "   App 会自动提取 #token= 密钥并保存局域网 / 5G 公网双路由；\n" +
                "3. 也可直接在手机浏览器打开此链接，点击「添加到主屏幕」即变全屏 App。",
            Location = new Point(12, 22),
            Size = new Size(486, 94),
            Font = new Font("Microsoft YaHei UI", 8.5f),
            ForeColor = Color.FromArgb(203, 213, 225)
        };
        guideBox.Controls.Add(guideText);

        var closeBtn = new Button
        {
            Text = "完成并关闭",
            Location = new Point(406, 290),
            Size = new Size(120, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(51, 65, 85),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            DialogResult = DialogResult.OK
        };
        closeBtn.FlatAppearance.BorderSize = 0;

        bodyPanel.Controls.Add(urlCaption);
        bodyPanel.Controls.Add(urlBox);
        bodyPanel.Controls.Add(_copyBtn);
        bodyPanel.Controls.Add(_statusLabel);
        bodyPanel.Controls.Add(guideBox);
        bodyPanel.Controls.Add(closeBtn);

        Controls.Add(bodyPanel);
        Controls.Add(headerPanel);
        AcceptButton = closeBtn;
        CancelButton = closeBtn;

        CopyUrlToClipboard();
    }

    private void CopyUrlToClipboard()
    {
        try
        {
            Clipboard.SetText(_url);
            _copyBtn.Text = "✔ 已复制到剪贴板";
            _copyBtn.BackColor = Color.FromArgb(22, 163, 74);
            _statusLabel.Text = "✔ 配对链接已复制，可直接发到手机粘贴！";
            _statusLabel.ForeColor = Color.FromArgb(74, 222, 128);
        }
        catch
        {
            _statusLabel.Text = "⚠ 剪贴板占用中，请手动全选复制上方链接。";
            _statusLabel.ForeColor = Color.FromArgb(250, 204, 21);
        }
    }
}
