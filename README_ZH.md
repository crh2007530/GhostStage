<div align="center">

# GhostStage

### 让 Windows AI Agent 在后台静默操控软件，**彻底不抢你的鼠标和键盘（MCP）**。

在 **Windows 10/11 家庭版** 直接运行，免装虚拟机——你在前台打游戏、写代码、刷视频，AI 在后台静默操控桌面软件、浏览器和 Office/PDF。

[![Windows 10/11 Home & Pro](https://img.shields.io/badge/Windows-10%2F11_家庭版_%26_专业版-0078D6?logo=windows)](#)
[![.NET 9 Native](https://img.shields.io/badge/.NET-9.0_免虚拟机-512BD4?logo=dotnet)](#)
[![MCP Server](https://img.shields.io/badge/MCP-Stdio_%26_HTTP-F59E0B)](#)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[English](README.md) | [简体中文](README_ZH.md) | [**⬇ 下载单文件 Release (Win x64)**](https://github.com/crh2007530/GhostStage/releases/latest)

<br/>

![GhostStage 实拍对比演示 — 前台打靶刷视频，后台小窗看 AI 静默干活](docs/assets/ghoststage-demo.gif)

<sub><b>15 秒实拍对比：</b> 前台打靶甩枪 / 刷视频丝毫不卡，后台小窗实时预览 AI 静默操控 Keil、Proteus 与 Word/PDF —— <b>物理鼠标被抢 0 次</b>。</sub>

</div>

---

## 30 秒极速接入

### 1. 下载单文件版（免安装）
前往 [**Releases**](https://github.com/crh2007530/GhostStage/releases/latest) 下载 **`GhostStage-win-x64.zip`**（已内置完整运行时，**无需另装 .NET 或虚拟机**），解压到如 `D:\GhostStage`，双击运行 **`GhostStage.exe`**。

> **提示**：开源未签名程序首次运行若弹 SmartScreen，点 **「更多信息」→「仍要运行」** 即可。双击托盘盾牌图标 → 点击 **「一键赋能本机 AI」** 可自动注入本机客户端；也可手动复制下方配置。

### 2. 复制即用的 MCP 配置片段

<details open>
<summary><b>Claude Desktop</b>（<code>%APPDATA%\Claude\claude_desktop_config.json</code>）</summary>

```json
{
  "mcpServers": {
    "ghoststage": {
      "command": "D:/GhostStage/GhostStage.exe",
      "args": ["--mcp-stdio"]
    }
  }
}
```

</details>

<details open>
<summary><b>Cursor</b>（<code>%USERPROFILE%\.cursor\mcp.json</code>）</summary>

```json
{
  "mcpServers": {
    "ghoststage": {
      "command": "D:/GhostStage/GhostStage.exe",
      "args": ["--mcp-stdio"]
    }
  }
}
```

</details>

<details open>
<summary><b>Antigravity（反重力）</b>（<code>%USERPROFILE%\.gemini\antigravity\mcp_config.json</code>）</summary>

```json
{
  "mcpServers": {
    "ghoststage": {
      "command": "D:/GhostStage/GhostStage.exe",
      "args": ["--mcp-stdio"]
    }
  }
}
```

</details>

*（将 `D:/GhostStage/GhostStage.exe` 替换为你实际解压路径，并保持 `GhostStage.exe` 在系统托盘运行即可。）*

---

## 核心优势对比

| 特性 | 前台桌面 Agent | 虚拟机 / Microsoft UFO² | **GhostStage** |
| :--- | :---: | :---: | :---: |
| **支持 Windows 10/11 家庭版** | ✅ | ❌（需专业版 + 32G 内存） | **✅ 原生 .NET 9（免虚拟机）** |
| **不抢物理鼠标与键盘** | ❌ 抢占光标 | ✅ | **✅ 后台舞台 + 焦点防火墙** |
| **直接复用已登录的本机软件** | ✅ | ❌ 需在虚拟机重装重登 | **✅ 直连桌面 / CDP / COM** |
| **本地鉴权与急停锁** | ⚠️ 裸奔 | ⚠️ 本地 | **✅ NTFS-ACL Bearer (`401`) + 急停锁 (`423`)** |

---

## 全局快捷键

* `Ctrl + Alt + G`：送当前窗口进入不可见后台舞台
* `Ctrl + Alt + P`：开关画中画小窗（不抢焦点，实时看 AI 后台干活）
* `Ctrl + Alt + R`：一键召回最近送入后台的窗口
* `Ctrl + Alt + Esc`：**全局紧急急停**（立即中止操控、召回窗口并锁死写接口）

---

<details>
<summary><b>更多进阶能力、21 个 MCP 工具与手机 5G 远程（点击展开）</b></summary>

### 进阶亮点
* **跨软件验证闭环 `run_pipeline`**：支持声明式 JSON 流程与 3 条内置闭环（`web_to_excel_pdf`、`web_to_word_pdf`、`keil_to_word_pdf`），带全量回读验真、PDF 结构校验与 20ms 防抢焦遥测。
* **纯自绘软件兜底 + 本地反射**：内置 Windows 离线 OCR + `AppMap` 缓存与 `~2ms/帧` 视觉反射引擎（`reflex_engine`）。
* **PixelCrew 像素群聊 & 手机 5G 远程**：`Ctrl + Alt + B` / `C` 打开 3-AI 群聊与额度条；支持局域网与 5G 公网自愈遥控（详见 [docs/MOBILE_AND_PIPELINE.md](docs/MOBILE_AND_PIPELINE.md)）。

### 21 个内置 MCP 工具
`list_windows` · `stage_window` · `recall_window` · `inspect_window_uia` · `act_window` · `fast_act` · `computer_use` · `capture_staged_window` · `get_firewall_stats` · `smart_dispatch` · `browser_cdp` · `wps_excel` · `wps_word` · `solidworks` · `keil_build` · `proteus_control` · `reflex_engine` · `file_time_machine` · `task_progress` · `crew_chat` · `run_pipeline`

### 从源码构建
```powershell
dotnet build GhostStage.csproj
dotnet publish GhostStage.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o dist
```

</details>
