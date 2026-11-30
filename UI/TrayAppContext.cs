using GhostStage.Core;
using GhostStage.Engines;
using GhostStage.Native;
using GhostStage.Server;

namespace GhostStage.UI;

internal sealed class TrayAppContext : ApplicationContext
{
    private const int HOTKEY_STAGE = 1001;
    private const int HOTKEY_RECALL = 1002;
    private const int HOTKEY_PIP = 1003;
    private const int HOTKEY_PANIC = 1004;
    private const int HOTKEY_CREW = 1005;
    private const int HOTKEY_CHAT = 1006;

    private readonly StageManager _stage;
    private readonly BrowserCdpEngine _mobileCdp = new();
    private readonly WorkflowPipelineEngine _mobilePipeline;
    private readonly LocalApiServer _apiServer;
    private readonly MobileRemoteServer _mobileServer;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly HotkeyMessageWindow _hotkeyWindow;
    private readonly PipPreviewForm _pipForm;
    private readonly PixelCrewForm _pixelCrewForm;
    private readonly ControlPanelForm _controlPanel;

    public TrayAppContext(int port, bool showPipInitially, int recoveredCount = 0)
    {
        _stage = new StageManager();
        _stage.StartHooks();

        _pipForm = new PipPreviewForm(_stage);
        // Ensure handle is always created on the main STA UI thread even with --no-pip
        _ = _pipForm.Handle;
        _pixelCrewForm = new PixelCrewForm();
        _ = _pixelCrewForm.Handle;
        if (showPipInitially)
        {
            _pipForm.Show();
            _pixelCrewForm.Show();
        }

        _menu = new ContextMenuStrip();
        _menu.Opening += (_, _) => RebuildMenu();

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = $"GhostStage v3.3 (127.0.0.1:{port})",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenControlPanel();

        _hotkeyWindow = new HotkeyMessageWindow();
        _hotkeyWindow.HotkeyPressed += OnHotkeyPressed;
        RegisterGlobalHotkeys();

        _stage.StateChanged += () => BeginInvokeSafe(RebuildMenu);

        _apiServer = new LocalApiServer(_stage, port, RunOnUiThread);
        _apiServer.Start();
        CrewChatBus.SetAssignmentPort(port);
        _stage.StateChanged += () => { if (_stage.PanicLocked) CrewChatBus.CancelAssignment(); };
        _mobilePipeline = new WorkflowPipelineEngine(_stage, _mobileCdp);
        // Mobile remote server is OFF by default for minimal attack surface; user opts in from Tray menu!
        _mobileServer = new MobileRemoteServer(_stage, _apiServer.StopReflex, RunOnUiThread, port + 1, args => _mobilePipeline.ExecuteAsync(args));
        CrewChatBus.AttachStage(_stage, RunOnUiThread, () => { if (!_pipForm.Visible) _pipForm.Show(); });

        _controlPanel = new ControlPanelForm(
            _stage,
            TogglePanic,
            () => _apiServer.LaunchDefaultCdpBrowserAsync());

        RebuildMenu();

        if (recoveredCount > 0)
        {
            _trayIcon.ShowBalloonTip(2500, "GhostStage", $"已自动恢复上次异常退出的 {recoveredCount} 个后台窗口到主屏。", ToolTipIcon.Info);
        }

        // Auto-resume dual-route (LAN + 5G HTTPS + self-healing beacon) if user previously enabled 5G remote
        if (MobileRemoteServer.IsAutoStartEnabled())
        {
            _ = Task.Run(async () =>
            {
                var (ok, _) = await _mobileServer.StartPublicTunnelAsync();
                if (ok)
                {
                    try { _pixelCrewForm.BeginInvoke(RebuildMenu); } catch { }
                }
            });
        }
    }

    private void RegisterGlobalHotkeys()
    {
        // Ctrl + Alt + G : Stage current foreground window
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_STAGE, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.G);
        // Ctrl + Alt + R : Recall latest staged window
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_RECALL, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.R);
        // Ctrl + Alt + P : Toggle PiP preview overlay
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_PIP, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.P);
        // Ctrl + Alt + Esc : Emergency Panic Stop (stop Reflex + recall all + lock)
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_PANIC, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.Escape);
        // Ctrl + Alt + B : Toggle 8-bit Pixel AI Crew floating HUD
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_CREW, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.B);
        // Ctrl + Alt + C : Toggle 3-AI Roundtable Group Chat window
        Win32.RegisterHotKey(_hotkeyWindow.Handle, HOTKEY_CHAT, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, (uint)Keys.C);
    }

    private void ToggleCrewChat()
    {
        if (!_pixelCrewForm.Visible) _pixelCrewForm.Show();
        _pixelCrewForm.ToggleChatDrawer();
        RebuildMenu();
    }

    private void TogglePixelCrew()
    {
        if (_pixelCrewForm.Visible) _pixelCrewForm.Hide();
        else _pixelCrewForm.Show();
        RebuildMenu();
    }

    private void TogglePanic()
    {
        if (_stage.PanicLocked)
        {
            _stage.ClearPanicLock();
            _trayIcon.ShowBalloonTip(1500, "GhostStage", "已解除急停锁定，恢复正常运行。", ToolTipIcon.Info);
        }
        else
        {
            _apiServer.StopReflex();
            _stage.TriggerPanicStop();
            _trayIcon.ShowBalloonTip(2000, "GhostStage 急停", "已停止所有后台反射并召回全部托管窗口！", ToolTipIcon.Warning);
        }
        RebuildMenu();
    }

    private void OpenControlPanel()
    {
        if (!_controlPanel.Visible) _controlPanel.Show();
        _controlPanel.RefreshUi();
        _controlPanel.Activate();
    }

    private void OnHotkeyPressed(int id)
    {
        switch (id)
        {
            case HOTKEY_STAGE:
                var fg = Win32.GetForegroundWindow();
                var res = _stage.StageWindow(fg);
                // Only show balloon tip if PiP preview is hidden so we never cover the PiP window
                if (res.ok && res.window is not null && !_pipForm.Visible)
                {
                    _trayIcon.ShowBalloonTip(1500, "GhostStage", $"已送入后台舞台：{res.window.Title}", ToolTipIcon.Info);
                }
                break;

            case HOTKEY_RECALL:
                _stage.RecallLatest();
                break;

            case HOTKEY_PIP:
                TogglePip();
                break;

            case HOTKEY_PANIC:
                TogglePanic();
                break;

            case HOTKEY_CREW:
                TogglePixelCrew();
                break;

            case HOTKEY_CHAT:
                ToggleCrewChat();
                break;
        }
    }

    private void TogglePip()
    {
        if (_pipForm.Visible) _pipForm.Hide();
        else _pipForm.Show();
        RebuildMenu();
    }

    private void RebuildMenu()
    {
        _menu.Items.Clear();

        var header = new ToolStripMenuItem($"GhostStage v2.2 · 拦截 {_stage.TotalBlockedFocusSteals} 次")
        {
            Enabled = false
        };
        _menu.Items.Add(header);

        var openPanel = new ToolStripMenuItem("打开控制中心 (日志 / 时光机 / 急停)");
        openPanel.Click += (_, _) => OpenControlPanel();
        _menu.Items.Add(openPanel);

        var panicItem = new ToolStripMenuItem(_stage.PanicLocked ? "解除急停锁定" : "紧急急停 (Ctrl+Alt+Esc)");
        panicItem.Click += (_, _) => TogglePanic();
        _menu.Items.Add(panicItem);

        _menu.Items.Add(new ToolStripSeparator());

        // Quick-stage submenu: pick any active desktop window with mouse
        var stageSub = new ToolStripMenuItem("送入后台舞台 (或按 Ctrl+Alt+G)");
        var candidates = _stage.ListDesktopWindows().Where(w => !w.IsStaged).Take(15).ToList();
        if (candidates.Count == 0)
        {
            stageSub.DropDownItems.Add(new ToolStripMenuItem("（无可托管窗口）") { Enabled = false });
        }
        else
        {
            foreach (var c in candidates)
            {
                var hwnd = new IntPtr(c.Hwnd);
                var label = c.Title.Length > 36 ? c.Title[..36] + "..." : c.Title;
                var item = new ToolStripMenuItem($"{label} [{c.ProcessName}]");
                item.Click += (_, _) => _stage.StageWindow(hwnd);
                stageSub.DropDownItems.Add(item);
            }
        }
        _menu.Items.Add(stageSub);
        _menu.Items.Add(new ToolStripSeparator());

        var staged = _stage.ListStagedWindows();
        if (staged.Count == 0)
        {
            _menu.Items.Add(new ToolStripMenuItem("（暂无后台托管窗口）") { Enabled = false });
        }
        else
        {
            foreach (var w in staged)
            {
                var hwnd = w.Hwnd;
                var label = w.Title.Length > 32 ? w.Title[..32] + "..." : w.Title;
                var item = new ToolStripMenuItem($"召回: {label} [{w.ProcessName}]");
                item.Click += (_, _) => _stage.RecallWindow(hwnd, activate: true);
                _menu.Items.Add(item);
            }
            _menu.Items.Add(new ToolStripSeparator());
            var recallAll = new ToolStripMenuItem("全部召回主屏 (Ctrl+Alt+R 召回最近)");
            recallAll.Click += (_, _) => _stage.RecallAll();
            _menu.Items.Add(recallAll);
        }

        _menu.Items.Add(new ToolStripSeparator());

        var fwItem = new ToolStripMenuItem("焦点防火墙 (防后台偷抢焦点)") { Checked = _stage.FirewallEnabled };
        fwItem.Click += (_, _) =>
        {
            _stage.FirewallEnabled = !_stage.FirewallEnabled;
            RebuildMenu();
        };
        _menu.Items.Add(fwItem);

        var pipItem = new ToolStripMenuItem("画中画预览窗 (Ctrl+Alt+P)") { Checked = _pipForm.Visible };
        pipItem.Click += (_, _) => TogglePip();
        _menu.Items.Add(pipItem);

        var crewItem = new ToolStripMenuItem("像素 AI 打工小队悬浮窗 (Ctrl+Alt+B)") { Checked = _pixelCrewForm.Visible };
        crewItem.Click += (_, _) => TogglePixelCrew();
        _menu.Items.Add(crewItem);

        var chatItem = new ToolStripMenuItem("💬 AI 像素内嵌群聊 (Ctrl+Alt+C)") { Checked = _pixelCrewForm.IsChatExpanded };
        chatItem.Click += (_, _) => ToggleCrewChat();
        _menu.Items.Add(chatItem);

        var tsIp = MobileRemoteServer.GetTailscaleIp();
        var tsItem = new ToolStripMenuItem(tsIp is not null
            ? $"🔒 开启 Tailscale 永久 5G 远程 ({tsIp}:{_mobileServer.Port} · 重启免重连)"
            : "🔒 Tailscale 永久 5G 远程 (未检测到 Tailscale，点击查看安装)");
        tsItem.Click += (_, _) =>
        {
            string? ip = MobileRemoteServer.GetTailscaleIp();
            if (ip is null)
            {
                MessageBox.Show(
                    "尚未检测到已登录的 Tailscale 网卡。\n\n只需 2 步即可实现「重启电脑也永久免重连」：\n1. 电脑和安卓手机各安装 Tailscale（https://tailscale.com/download）并登录同一账号；\n2. 回到这里再点一次此菜单，即可生成永久不变的 5G 加密访问地址！",
                    "GhostStage · Tailscale 永久远程指南",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }
            if (_mobileServer.IsRunning && _mobileServer.BoundIp != ip)
                _mobileServer.Stop();
            if (!_mobileServer.Start(bindIpOverride: ip, persistentToken: true))
            {
                MessageBox.Show("绑定 Tailscale 网卡失败，请检查端口占用。", "GhostStage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            RebuildMenu();
            string url = _mobileServer.GetMobileUrl(includeToken: true);
            using var dlg = new MobileQrForm(
                "🔒 Tailscale 永久 5G 远程配对",
                url,
                "重启电脑地址与密钥均不变，适合出门 5G 永久秒连。");
            dlg.ShowDialog();
        };
        _menu.Items.Add(tsItem);

        var publicMobileItem = new ToolStripMenuItem(_mobileServer.IsPublicTunnelRunning
            ? "🌐 公网 5G 远程已开启 (HTTPS) · 点击复制链接"
            : "🌐 开启公网 5G 远程群聊 (出门免同WiFi · HTTPS加密)");
        publicMobileItem.Click += async (_, _) =>
        {
            _trayIcon.ShowBalloonTip(2000, "GhostStage", "正在建立加密 HTTPS 公网隧道（约 3~8 秒）...", ToolTipIcon.Info);
            var (ok, urlOrErr) = await _mobileServer.StartPublicTunnelAsync();
            RebuildMenu();
            if (!ok)
            {
                MessageBox.Show(urlOrErr, "GhostStage 公网远程启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using var dlg = new MobileQrForm(
                "🌐 公网 5G 加密远程配对 (HTTPS)",
                urlOrErr,
                "全程 HTTPS 加密 + 独立手机密钥，出门 4G/5G 随时可用，无需同 Wi-Fi。");
            dlg.ShowDialog();
        };
        _menu.Items.Add(publicMobileItem);

        var mobileItem = new ToolStripMenuItem(_mobileServer.IsRunning && !_mobileServer.IsPublicTunnelRunning
            ? $"📱 局域网手机远程已开启 ({_mobileServer.BoundIp}:{_mobileServer.Port}) · 复制链接"
            : $"📱 开启局域网手机远程 (同WiFi极速版)");
        mobileItem.Click += (_, _) =>
        {
            if (!_mobileServer.IsRunning)
            {
                if (!_mobileServer.Start())
                {
                    MessageBox.Show("启动手机远程服务失败，请检查端口是否被占用。", "GhostStage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                RebuildMenu();
            }
            string url = _mobileServer.GetMobileUrl(includeToken: true);
            using var dlg = new MobileQrForm(
                $"📱 局域网手机远程配对 ({_mobileServer.BoundIp}:{_mobileServer.Port})",
                url,
                $"已绑定单网卡 {_mobileServer.BoundIp} 并启用独立作用域密钥，同 Wi-Fi 极速直连。");
            dlg.ShowDialog();
        };
        _menu.Items.Add(mobileItem);

        if (_mobileServer.IsRunning)
        {
            var stopMobile = new ToolStripMenuItem("🔒 关闭手机远程局域网端口");
            stopMobile.Click += (_, _) => { MobileRemoteServer.SetAutoStartEnabled(false); _mobileServer.Stop(); RebuildMenu(); };
            _menu.Items.Add(stopMobile);
        }

        var restoreItem = new ToolStripMenuItem($"文件时光机：一键还原上次修改 (共 {FileTimeMachine.ListBackups().Count} 份)");
        restoreItem.Enabled = FileTimeMachine.ListBackups().Count > 0;
        restoreItem.Click += (_, _) =>
        {
            var r = FileTimeMachine.Restore();
            _trayIcon.ShowBalloonTip(2000, "GhostStage 时光机", r.message, r.ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
            RebuildMenu();
        };
        _menu.Items.Add(restoreItem);

        var autoStartItem = new ToolStripMenuItem("开机自启") { Checked = AutoStartManager.IsEnabled() };
        autoStartItem.Click += (_, _) =>
        {
            AutoStartManager.SetEnabled(!AutoStartManager.IsEnabled());
            RebuildMenu();
        };
        _menu.Items.Add(autoStartItem);

        _menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("全部召回并退出");
        exitItem.Click += (_, _) => ExitThread();
        _menu.Items.Add(exitItem);
    }

    private T RunOnUiThread<T>(Func<T> func)
    {
        if (_pipForm.IsDisposed || !_pipForm.IsHandleCreated)
            return func();

        if (!_pipForm.InvokeRequired)
            return func();

        return (T)_pipForm.Invoke(func);
    }

    private void BeginInvokeSafe(Action action)
    {
        if (_pipForm.IsDisposed) return;
        if (_pipForm.IsHandleCreated && _pipForm.InvokeRequired)
            _pipForm.BeginInvoke(action);
        else
            action();
    }

    protected override void ExitThreadCore()
    {
        CrewChatBus.CancelAssignment();
        Win32.UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_STAGE);
        Win32.UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_RECALL);
        Win32.UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_PIP);
        Win32.UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_PANIC);
        Win32.UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_CREW);

        _mobileServer.Dispose();
        _mobileCdp.Dispose();
        _apiServer.Dispose();
        _stage.Dispose();
        _controlPanel.Dispose();
        _pixelCrewForm.Dispose();
        _pipForm.Dispose();
        _hotkeyWindow.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        base.ExitThreadCore();
    }

    private sealed class HotkeyMessageWindow : NativeWindow, IDisposable
    {
        public event Action<int>? HotkeyPressed;

        public HotkeyMessageWindow()
        {
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_HOTKEY)
            {
                HotkeyPressed?.Invoke(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
                DestroyHandle();
        }
    }
}
