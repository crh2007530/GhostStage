using GhostStage.Core;
using GhostStage.Native;

namespace GhostStage.UI;

/// <summary>
/// Non-activating, draggable Picture-in-Picture preview overlay in the bottom-right corner.
/// Supports cycling across multiple staged windows without ever stealing focus.
/// </summary>
internal sealed class PipPreviewForm : Form
{
    private readonly StageManager _stage;
    private readonly PictureBox _pictureBox;
    private readonly Label _titleLabel;
    private readonly Panel _statusDot;
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;
    private readonly Button _recallBtn;
    private readonly Panel _taskBarPanel;
    private readonly Label _taskLabel;
    private readonly Panel _progressTrack;
    private readonly Panel _progressFill;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    private IntPtr _currentHwnd = IntPtr.Zero;
    private int _selectedIndex;
    private bool _dragging;
    private bool _resizing;
    private Point _dragStartScreen;
    private Point _dragStartForm;
    private Size _resizeStartSize;

    public PipPreviewForm(StageManager stage)
    {
        _stage = stage;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(24, 24, 28);
        Size = new Size(360, 242);
        Opacity = 0.94;

        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(workArea.Right - Width - 16, workArea.Bottom - Height - 16);

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 32,
            BackColor = Color.FromArgb(34, 34, 42),
            Padding = new Padding(8, 4, 6, 4),
            Cursor = Cursors.SizeAll
        };

        _statusDot = new Panel
        {
            Size = new Size(8, 8),
            Location = new Point(8, 12),
            BackColor = Color.FromArgb(34, 197, 94)
        };

        _recallBtn = MakeHeaderButton("召回", 48, Color.FromArgb(59, 130, 246));
        _recallBtn.Click += (_, _) =>
        {
            if (_currentHwnd != IntPtr.Zero)
                _stage.RecallWindow(_currentHwnd, activate: true);
        };

        _nextBtn = MakeHeaderButton("▶", 24, Color.FromArgb(55, 55, 68));
        _nextBtn.Click += (_, _) => { _selectedIndex++; RefreshPreview(); };

        _prevBtn = MakeHeaderButton("◀", 24, Color.FromArgb(55, 55, 68));
        _prevBtn.Click += (_, _) => { _selectedIndex--; RefreshPreview(); };

        _titleLabel = new Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 0, 4, 0),
            ForeColor = Color.FromArgb(230, 230, 240),
            Font = new Font("Microsoft YaHei UI", 8.5f),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "GhostStage · 暂无托管窗口",
            Cursor = Cursors.SizeAll
        };

        WireDrag(header);
        WireDrag(_titleLabel);

        header.Controls.Add(_statusDot);
        header.Controls.Add(_titleLabel);
        header.Controls.Add(_prevBtn);
        header.Controls.Add(_nextBtn);
        header.Controls.Add(_recallBtn);

        _pictureBox = new PictureBox
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.FromArgb(18, 18, 22)
        };

        // Live task progress HUD bar at the bottom of PiP
        _taskBarPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 36,
            BackColor = Color.FromArgb(28, 31, 40),
            Padding = new Padding(8, 4, 18, 4),
            Visible = false
        };
        _taskLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 17,
            ForeColor = Color.FromArgb(220, 232, 248),
            Font = new Font("Microsoft YaHei UI", 8f),
            AutoEllipsis = true,
            Text = ""
        };
        _progressTrack = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 6,
            BackColor = Color.FromArgb(51, 65, 85)
        };
        _progressFill = new Panel
        {
            Dock = DockStyle.Left,
            Width = 0,
            BackColor = Color.FromArgb(34, 197, 94)
        };
        _progressTrack.Controls.Add(_progressFill);
        _taskBarPanel.Controls.Add(_taskLabel);
        _taskBarPanel.Controls.Add(_progressTrack);

        Controls.Add(_pictureBox);
        Controls.Add(_taskBarPanel);
        Controls.Add(header);

        var resizeGrip = new Panel
        {
            Size = new Size(14, 14),
            BackColor = Color.FromArgb(75, 85, 99),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Location = new Point(Width - 14, Height - 14),
            Cursor = Cursors.SizeNWSE
        };
        resizeGrip.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _resizing = true;
            _dragStartScreen = Cursor.Position;
            _resizeStartSize = Size;
        };
        resizeGrip.MouseMove += (_, _) =>
        {
            if (!_resizing) return;
            var cur = Cursor.Position;
            Size = new Size(
                Math.Clamp(_resizeStartSize.Width + (cur.X - _dragStartScreen.X), 240, 1200),
                Math.Clamp(_resizeStartSize.Height + (cur.Y - _dragStartScreen.Y), 160, 800));
        };
        resizeGrip.MouseUp += (_, _) => _resizing = false;
        Controls.Add(resizeGrip);
        resizeGrip.BringToFront();

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 450 };
        _refreshTimer.Tick += (_, _) => RefreshPreview();
        _refreshTimer.Start();
    }

    private static Button MakeHeaderButton(string text, int width, Color backColor)
    {
        var btn = new Button
        {
            Text = text,
            Dock = DockStyle.Right,
            Width = width,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White,
            BackColor = backColor,
            Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold),
            TabStop = false,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        return btn;
    }

    private void WireDrag(Control ctrl)
    {
        ctrl.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _dragStartScreen = Cursor.Position;
            _dragStartForm = Location;
        };
        ctrl.MouseMove += (_, _) =>
        {
            if (!_dragging) return;
            var cur = Cursor.Position;
            Location = new Point(
                _dragStartForm.X + (cur.X - _dragStartScreen.X),
                _dragStartForm.Y + (cur.Y - _dragStartScreen.Y));
        };
        ctrl.MouseUp += (_, _) => _dragging = false;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST;
            return cp;
        }
    }

    private void RefreshPreview()
    {
        if (!Visible) return;

        // Update live task progress HUD bar
        var activeTasks = TaskProgressTracker.ListActive();
        if (activeTasks.Count > 0)
        {
            var top = activeTasks[0];
            _taskBarPanel.Visible = true;
            string extra = activeTasks.Count > 1 ? $" (+{activeTasks.Count - 1}个并行)" : "";
            _taskLabel.Text = $"{top.Title} {top.Percent}% · {top.StatusText}{extra}";
            _progressFill.BackColor = top.State == "failed"
                ? Color.FromArgb(239, 68, 68)
                : top.State == "done" ? Color.FromArgb(34, 197, 94) : Color.FromArgb(59, 130, 246);
            _progressFill.Width = Math.Clamp((int)(_progressTrack.Width * (top.Percent / 100.0)), 0, _progressTrack.Width);
        }
        else
        {
            _taskBarPanel.Visible = false;
        }

        var staged = _stage.ListStagedWindows();
        if (staged.Count == 0)
        {
            _currentHwnd = IntPtr.Zero;
            _statusDot.BackColor = Color.FromArgb(148, 163, 184);
            _titleLabel.Text = $"GhostStage · 空闲 (已拦截 {_stage.TotalBlockedFocusSteals} 次)";
            _recallBtn.Enabled = false;
            _prevBtn.Visible = false;
            _nextBtn.Visible = false;
            ClearImage();
            return;
        }

        _selectedIndex = ((_selectedIndex % staged.Count) + staged.Count) % staged.Count;
        var target = staged[_selectedIndex];
        _currentHwnd = target.Hwnd;
        _recallBtn.Enabled = true;
        _prevBtn.Visible = staged.Count > 1;
        _nextBtn.Visible = staged.Count > 1;

        _statusDot.BackColor = target.BlockedFocusSteals > 0
            ? Color.FromArgb(245, 158, 11)
            : Color.FromArgb(34, 197, 94);

        _titleLabel.Text = $"[{_selectedIndex + 1}/{staged.Count}] {target.Title} (拦截:{target.BlockedFocusSteals})";

        if (Interlocked.CompareExchange(ref _capturing, 1, 0) == 0)
        {
            var captureHwnd = target.Hwnd;
            _ = Task.Run(() =>
            {
                Bitmap? bmp = null;
                try
                {
                    bmp = _stage.CaptureWindowBitmap(captureHwnd, cropDwmShadow: true);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _capturing, 0);
                }

                if (bmp is null) return;
                try
                {
                    if (IsDisposed || !IsHandleCreated) { bmp.Dispose(); return; }
                    BeginInvoke(() =>
                    {
                        if (IsDisposed || _currentHwnd != captureHwnd) { bmp.Dispose(); return; }
                        var old = _pictureBox.Image;
                        _pictureBox.Image = bmp;
                        old?.Dispose();
                    });
                }
                catch { bmp.Dispose(); }
            });
        }
    }

    private int _capturing;

    private void ClearImage()
    {
        if (_pictureBox.Image is not null)
        {
            var old = _pictureBox.Image;
            _pictureBox.Image = null;
            old.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
            ClearImage();
        }
        base.Dispose(disposing);
    }
}
