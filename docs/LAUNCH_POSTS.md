# GhostStage v3.3.0 — GitHub Launch & Community Promo Kit

---

## 1. GitHub Repository Metadata

### Repo Description (English)
> Zero-mouse-hijack Windows Home MCP Server (.NET 9, 0.4MB DLL). 21 MCP tools, 8-bit PixelCrew 3-AI HUD + live quota bars, verified cross-app `run_pipeline`, Android APK & 5G HTTPS remote PiP, and atomic NTFS-ACL security.

### Repo Description (中文)
> Windows 家庭版零抢鼠标 MCP 底座（纯 .NET 9，0.4MB 核心 DLL）。21 个 MCP 工具、8-bit 像素三 AI 纸飞机群聊与实时额度条、全量回读验证 `run_pipeline`、原生 Android APK & 5G 远程画中画，以及原子级 NTFS-ACL 本地零信任鉴权。

### 12 GitHub Topics / Keywords
```text
mcp-server, windows-automation, computer-use, ai-agent, deepseek, codex, antigravity, csharp, dotnet, zero-mouse-hijack, android-remote, pixel-art
```

---

## 2. Launch Post — Linux.do

**标题：**
`【开源】GhostStage v3.3.0：Windows 家庭版零抢鼠标 MCP 底座——0.4MB 原生 .NET 9，8-bit 像素三 AI 纸飞机打工 + 实时额度条 + Android 5G 远程画中画`

**正文：**
玩 Windows Computer Use / MCP 的佬友应该都遇到过两个痛点：
1. **前台 Agent 疯狂抢鼠标/剪贴板**，AI 在干活你只能干瞪眼；
2. **微软 UFO² / 虚拟机沙盒** 强依赖 Windows Pro + 32G 内存，还得在沙盒里重新登录所有软件。

所以我用纯 **.NET 9（零外部 NuGet 依赖，核心 DLL ~0.4 MB / 单文件 EXE ~25 MB）** 写了 **GhostStage v3.3.0**，直接在你的 **Windows 10/11 家庭版** 上后台静默跑 AI，全程不抢物理鼠标和剪贴板：

- **21 个内置 MCP 工具**：覆盖 Chrome/Edge 持久 CDP、WPS 表格/文字 COM、SolidWorks COM、Keil 无头编译、Proteus、系统原生离线 OCR + AppMap 缓存，以及 `~2ms/帧` 的 System 1 本地视觉反射引擎。
- **8-bit PixelCrew 像素小队 + 实时额度条 (`Ctrl+Alt+B / C`)**：桌面悬浮像素小人实时显示 **DeepSeek / Codex (GPT) / Antigravity** 状态和实时余额/额度条，还能用 `crew_chat` 让三大 AI 抛物线飞纸飞机圆桌协作。
- **通用声明式 `run_pipeline` 闭环**：支持自定义 `steps: [...]` JSON 或 3 条内置预设（`web_to_excel_pdf` / `web_to_word_pdf` / `keil_to_word_pdf`），自带 **20ms 前台/光标/剪贴板零容忍遥测**、**100% 全量单元格/正文回读验真**和 **PDF 结构级校验**。
- **原生 Android APK + 5G 远程 PWA**：自带 Kotlin 双路由容灾 App（局域网 900ms 测速直连 / Cloudflare 5G HTTPS 隧道 / Tailscale 永久模式），手机上直接看 1.5s 实时小窗画中画 + 一键触发 `run_pipeline`。
- **本地零信任安全**：默认本地 Bearer Token（原子级当前用户独占 NTFS ACL，`401`）、跨源 CSRF 防护（`403`）、以及 `Ctrl+Alt+Esc` 统一急停锁（`423`，仅限本机解锁，运行中步间实时截断）。

仓库地址：`<你的 GitHub 仓库链接>`
欢迎提 Issue / PR，觉得好用的话点个 Star 支持一下！

---

## 3. Launch Post — V2EX (分享创造)

**标题：**
`开源一个只有 0.4MB 的 Windows 家庭版零抢鼠标 MCP Server：带 8-bit 像素三 AI 群聊、全量回读验证闭环与 Android 5G 远程控制`

**正文：**
做了一个面向 Windows 10/11 Home 的原生 .NET 9 MCP 底座 **GhostStage v3.3.0**，核心目标是不开虚拟机、不抢当前物理鼠标和剪贴板，让 Codex / Antigravity / DeepSeek / Cursor / Claude Desktop 直接操控本机已登录的桌面软件与网页。

主要特性（均已实测通过）：
1. **极简原生体积**：纯 .NET 9，无外部 NuGet 依赖，核心 DLL ~0.4 MB，单文件发布 EXE ~25 MB。
2. **通用声明式跨软件管道 `run_pipeline`**：支持任意 `steps: [...]` 编排（浏览器 CDP 提取 → WPS Excel/Word 写入 → 全量回读比对 → PDF 导出与结构校验 / Keil 编译），期间以 20ms 频率采样 `GetForegroundWindow` / `GetCursorPos` / `GetClipboardSequenceNumber`，有任何切窗或剪贴板污染直接判定失败。
3. **默认本地零信任边界**：
   - `%LocalAppData%\GhostStage\auth.token` 使用原子级当前用户独占 NTFS ACL 创建，除 `/health` 外全接口强制 Bearer 鉴权（`401`）；
   - 非本地 `Origin` 拦截（`403`）；
   - `Ctrl+Alt+Esc` 或 `/panic` 触发全局 `423` 锁，仅允许本机 UI 解锁，并可在管道运行中实时截断。
4. **8-bit PixelCrew HUD & 原生 Android APK**：桌面像素小队实时展示 DeepSeek / Codex / Antigravity 额度条与纸飞机群聊；手机端支持局域网 / Cloudflare `trycloudflare.com` / Tailscale 永久模式远程查看小窗画中画并触发管道。

项目源码 & 文档：`<你的 GitHub 仓库链接>`

---

## 4. Launch Post — B站 / 小红书

**标题：**
`把三大 AI 养在桌面当像素打工人！不抢鼠标、不装虚拟机，手机 5G 还能远程监工！`

**文案：**
写了个开源小工具 **GhostStage v3.3.0**（纯 .NET 9 只有 25MB 单文件，Windows 家庭版就能跑）：

✨ **你干你的活，AI 在后台干它的活**
按下 `Ctrl+Alt+G` 把软件丢进隐形后台舞台，AI 用 **21 个 MCP 工具** 在后台操作网页、WPS 表格/文档、SolidWorks、Keil，全程 **不抢你的鼠标、不覆盖剪贴板**！

👾 **桌面 8-bit 像素打工小队**
桌面角落养了 **DeepSeek、GPT (Codex)、Antigravity** 三个像素小人：
- 头顶实时显示 **剩余额度/余额进度条**；
- 讨论方案时会在小人之间 **丢纸飞机** 传话！

📱 **出门 5G 也能手机远程监工**
配套原生 **Android APK** + 加密 5G 隧道，手机上直接看电脑后台实时小窗画面，还能一键触发「网页抓取 → WPS 表格 → 转 PDF 验真」全自动闭环！

🛑 **极度安心的物理急停键**
随时按 `Ctrl+Alt+Esc` 一键急停，立刻召回所有窗口并锁死一切写入（只能本机解锁）。

开源地址放评论区/主页简介啦，欢迎 Star 🌟！
`#开源项目 #AI工具 #MCP #Windows效率神器 #独立开发 #像素风`
