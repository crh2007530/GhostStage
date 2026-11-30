# GhostStage (v3.3.0) · 简体中文文档

### 让 DeepSeek、Codex (GPT) 与 Antigravity 在 Windows 家庭版后台静默打工——**不抢鼠标、不装虚拟机、不吃 32G 内存。**

> **纯 .NET 9 原生零依赖（核心 DLL ~0.4 MB / 单文件 EXE ~25 MB）· 21 个 MCP 工具 · 8-bit 像素小队纸飞机群聊 + 三大 AI 实时额度条 · 声明式跨软件可验证闭环 `run_pipeline` · 原生 Android APK & 5G HTTPS 手机远程画中画 · 原子级 NTFS-ACL 鉴权 & 仅限本机解锁的急停锁**

[English](README.md) | [简体中文](README_ZH.md) | [手机远程与工作流管道指南](docs/MOBILE_AND_PIPELINE.md) | [Android APK 构建](.github/workflows/android-apk.yml) | [当前能力评估](docs/CAPABILITY_REVIEW_ZH.md)

---

让 **Codex (GPT)、反重力 (Antigravity)、DeepSeek Harness、Cursor、Claude Desktop** 在后台静默操控你本机已登录的任意软件、网页、WPS、SolidWorks、Keil/Proteus、甚至实时小游戏——**全程不抢物理鼠标、不覆盖剪贴板、不弹窗打断你干活**。

## v3.3.0 核心亮点

1. **企业级本地零信任安全底座**：
   * **默认本地 Bearer 鉴权（`401`）**：启动时在 `%LocalAppData%\GhostStage\auth.token` 生成随机会话密钥，并通过 **原子级当前用户独占 NTFS ACL** 写入（禁用权限继承，拒绝不安全的明文降级写入）。除 `/health` 外所有接口均强制校验 `Authorization: Bearer <token>`。
   * **跨源 CSRF 防护（`403`）**：拦截一切来自外部网页域名的非本地 `Origin` 请求。
   * **统一急停锁（`423`，仅限本机解锁）**：按下 `Ctrl + Alt + Esc`、托盘急停或调用 `POST /panic` 后，立刻停止反射引擎、召回后台窗口、运行中管道步间实时截断，并锁死全部写操作 HTTP 接口（`423`）与写操作 MCP 工具；**仅允许本机 UI/托盘人工解锁**，杜绝远程绕过。
2. **通用声明式 `run_pipeline` 跨软件验证闭环**：
   * 同时支持 **自定义声明式 `steps: [...]` 数组**（`browser_extract` / `wps_excel_write_verify` / `wps_word_write_verify` / `wps_export_pdf_verify` / `keil_build`，支持 `{{title}}`/`{{body}}` 模板变量）与 **3 条内置旗舰闭环**（`web_to_excel_pdf`、`web_to_word_pdf`、`keil_to_word_pdf`）。
   * 全程开启 **20ms 前台切窗/光标/剪贴板零容忍遥测**、**100% 全量单元格/正文回读验真**与 **PDF 结构级验真**（校验 `%PDF-`、`xref`/`startxref`、`/Type /Page` 对象及二进制流）。
3. **8-bit PixelCrew 像素小队 HUD（`Ctrl + Alt + B` / `Ctrl + Alt + C`）**：
   * 桌面悬浮像素小队实时展示 **DeepSeek、GPT、Antigravity** 工作状态与 **实时额度/燃料条**（`AiQuotaMonitor`）。
   * 内置 **纸飞机 3-AI 圆桌群聊抽屉**（配合 `crew_chat` MCP 工具），三大 AI 在像素小人之间抛物线飞递纸飞机协作讨论。
4. **可选手机远程 PWA（默认关闭，`:18924` 端口）**：
   * **局域网模式**：仅绑定检测到的单一局域网 IPv4 网卡。
   * **Cloudflare 5G HTTPS 隧道**：本地仅监听 `127.0.0.1:18924`，通过 `cloudflared` 自动拉起端到端 HTTPS 公网隧道，出门 5G 秒连。
   * **Tailscale 永久 5G 模式**：绑定 Tailscale 虚拟网卡并持久化独立手机密钥，重启电脑地址与密钥均不变，手机浏览器「添加到主屏幕」即变全屏 App。
5. **任意陌生软件突破 + 双脑架构 + 四合一后台通道**：
   * **UIA + Windows 原生离线 OCR + AppMap 缓存**：0 UIA 节点的纯自绘软件也能离线识字建图并毫秒级复用。
   * **System 1 视觉反射引擎**：`~2ms/帧` 本地高速执行（如 `fruit_ninja` 避炸弹、`watch_color` 变绿秒点），0 云端 Token。
   * **四合一后台直连**：Chrome/Edge 持久 CDP + WPS COM + SolidWorks COM + Keil 无头编译 / Proteus 后台仿真，配套 **文件时光机** 一键还原。

👉 详细架构图、自定义 `run_pipeline` JSON 复制即用示例与手机远程配置步骤，请参阅 **[docs/MOBILE_AND_PIPELINE.md](docs/MOBILE_AND_PIPELINE.md)**。

## 全局快捷键
* `Ctrl + Alt + G`：送当前窗口入后台舞台（有副屏优先放副屏）
* `Ctrl + Alt + R`：一键召回主屏
* `Ctrl + Alt + P`：开关画中画预览窗（可拖拽移动与右下角拉大缩小）
* `Ctrl + Alt + B`：开关 8-bit PixelCrew 像素 AI 小队悬浮窗
* `Ctrl + Alt + C`：展开/收起像素内嵌 3-AI 纸飞机群聊抽屉
* `Ctrl + Alt + Esc`：全局紧急急停（触发 `423` 全链路锁死，仅限本机解锁）

## 21 个内置 MCP 工具
`list_windows` · `stage_window` · `recall_window` · `inspect_window_uia` · `act_window` · `fast_act` · `computer_use` · `capture_staged_window` · `get_firewall_stats` · `smart_dispatch` · `browser_cdp` · `wps_excel` · `wps_word` · `solidworks` · `keil_build` · `proteus_control` · `reflex_engine` · `file_time_machine` · `task_progress` · `crew_chat` · `run_pipeline`

## 从源码构建
```powershell
dotnet build GhostStage.csproj
dotnet publish GhostStage.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o dist
```
