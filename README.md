<div align="center">

# GhostStage (v3.3.0)

### Let DeepSeek, Codex & Antigravity work silently in the background on Windows Home — **zero mouse hijack, zero VM, zero 32GB RAM tax.**

**Native .NET 9 MCP Server (~0.4 MB DLL / ~25 MB EXE) · 21 MCP Tools · 8-bit PixelCrew 3-AI Paper-Airplane HUD + Live Quota Bars · Verified Cross-App `run_pipeline` · Android APK & 5G HTTPS Remote PiP · Atomic NTFS-ACL Auth & Local-Only Panic Stop.**

[![Windows 10/11 Home & Pro](https://img.shields.io/badge/Windows-10%2F11%20Home%20%26%20Pro-0078D6?logo=windows)](#)
[![.NET 9](https://img.shields.io/badge/.NET-9.0%20Native-512BD4?logo=dotnet)](#)
[![Core DLL](https://img.shields.io/badge/Core%20DLL-~0.4%20MB%20%7C%20Single%20EXE%20~25%20MB-22C55E)](#)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-21-F59E0B)](#)
[![Android APK](https://img.shields.io/badge/Android-Native%20Kotlin%20APK-3DDC84?logo=android)](.github/workflows/android-apk.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[English](README.md) | [简体中文](README_ZH.md) | [Download Latest Release (Win10/11 x64)](https://github.com/crh2007530/GhostStage/releases/latest) | [Mobile Remote & Pipeline Guide](docs/MOBILE_AND_PIPELINE.md) | [Capability review (中文)](docs/CAPABILITY_REVIEW_ZH.md)

<br/>

<a href="https://github.com/crh2007530/GhostStage/releases/latest">
  <img src="https://img.shields.io/badge/⬇_Download_GhostStage_v3.3.0-Win10%2F11_Home_%26_Pro_(No_VM)-16A34A?style=for-the-badge" alt="Download GhostStage v3.3.0"/>
</a>

<br/><br/>

![GhostStage v3.3.0 Live Demo — Zero Mouse Hijack Multi-AI Engineering](docs/assets/ghoststage-demo.gif)

<sub>Real screen recording: foreground Aim Trainer &amp; Douyin at full speed while Antigravity (Keil uVision5), Codex/GPT (Proteus 8.17 blank-to-oscilloscope), and DeepSeek (6,757-char report in Notepad → Word/PDF) execute silently in the background with <strong>0 mouse hijacks</strong>. Bottom live panels are shown for demo visibility only.</sub>

</div>

---

> **30-Second Magic**: Launch `GhostStage.exe`, hit **`Ctrl + Alt + G`** to banish any app to the invisible background stage, **`Ctrl + Alt + P`** for a non-activating PiP preview, and **`Ctrl + Alt + B` / `C`** to watch your **8-bit PixelCrew** (DeepSeek + Codex/GPT + Antigravity) pass paper-airplane messages with **live quota bars**—or control it all from your **Android phone over 5G HTTPS** while keeping 100% control of your mouse and keyboard.

---

## Why GhostStage?

Current Windows AI computer-use tools force an ugly trade-off:
* **Foreground agents** hijack your physical mouse and keyboard — you have to sit hands-off and watch.
* **Heavy VMs / Microsoft UFO² PiP** require **Windows Pro + 32GB RAM**, eat 8GB+ memory, and force you to reinstall and re-login every app inside a sandbox.

**GhostStage v3.3.0** solves this on **any Windows 10/11 Home laptop** with a native .NET 9 binary (**~0.4 MB core DLL / ~25 MB single-file EXE**) and **zero external NuGet dependencies**:

| Feature | `agent-desktop` | Microsoft `UFO²` | VM / Sandbox | **GhostStage v3.3.0** |
| :--- | :---: | :---: | :---: | :---: |
| **Works on Windows Home** | ✅ | ❌ (Pro only) | ❌ (Heavy) | **✅ Native .NET 9 (No VM)** |
| **Zero Mouse Hijack + Focus Firewall** | ⚠️ Partial | ✅ | ✅ | **✅ 20ms Telemetry + Panic Stop** |
| **Security & Auth** | ❌ Open | ⚠️ Local | ✅ Isolated | **✅ Atomic NTFS-ACL Bearer (`401`) + CSRF (`403`) + Panic (`423`)** |
| **Declarative Cross-App Pipelines** | ❌ | ⚠️ Ad-hoc | ❌ | **✅ `run_pipeline` (`steps` + 3 presets + PDF/Read-back Verify)** |
| **Unknown Custom-Drawn Apps (Zero-UIA)** | ❌ Blind | ⚠️ Slow VLM | ⚠️ Slow VLM | **✅ Built-in Offline OCR + AppMap Cache** |
| **Web / WPS / SolidWorks / Keil** | ❌ | ⚠️ Partial | ❌ Too heavy | **✅ Native CDP + COM + CLI** |
| **Real-time Games / Millisecond Vision** | ❌ | ❌ | ❌ | **✅ System 1 Reflex (~2ms/frame)** |
| **Multi-AI HUD & Mobile Remote** | ❌ | ❌ | ❌ | **✅ 8-bit PixelCrew + Quota Bar + Opt-in 5G PWA** |

---

## Architecture & Security (v3.3.0)

```mermaid
flowchart LR
    AI["System 2: Codex / Claude / Cursor / Antigravity / DSH"] -->|MCP stdio / HTTP + Bearer Token| API["LocalApiServer (127.0.0.1:18923)\n401 Bearer · 403 CSRF · 423 Panic"]
    MOB["Mobile Remote PWA (Opt-in :18924)\nLAN / Cloudflare 5G HTTPS / Tailscale"] -->|Scoped #token + Pre-Auth Gate| API
    API --> PIPE["run_pipeline Engine\nCustom steps + 3 Presets + 20ms Telemetry"]
    API --> FW["Invisible Stage + Focus Firewall + PiP HUD"]
    API --> CREW["8-bit PixelCrew HUD\n3-AI Paper-Airplane Chat + Live Quota Bar"]
    PIPE --> CDP["Chrome/Edge Persistent CDP Pool"]
    PIPE --> COM["WPS / SolidWorks COM + File Time Machine"]
    PIPE --> EMB["Keil Headless CLI + Proteus UIA"]
    API --> AM["AppMap Cache (UIA + Windows Offline OCR)"]
    API --> RFX["System 1 Local Reflex (~2ms/frame)"]
```

### Zero-Trust Local Security Model
* **Default Local Bearer Token (`401 Unauthorized`)**: Generates a per-session cryptographically random token at `%LocalAppData%\GhostStage\auth.token` using **atomic current-user-only NTFS ACLs** (`FileSystemAclExtensions.Create` with inheritance disabled; refuses insecure plaintext writes). Every HTTP endpoint except `/health` requires `Authorization: Bearer <token>`.
* **Cross-Origin CSRF Guard (`403 Forbidden`)**: Any HTTP request carrying a non-local `Origin` header is immediately rejected.
* **Unified Panic Stop (`423 Locked`, Local-Only Unlock)**: Triggered by `Ctrl + Alt + Esc`, the tray menu, or `POST /panic`. Immediately halts System 1 Reflex, recalls all staged windows, aborts running pipelines mid-step, and blocks all state-mutating HTTP routes (`423`) and MCP tools. Unlocking is **strictly local-only** via the desktop UI/tray.

---

## Key Capabilities in v3.3.0

* **Universal Declarative `run_pipeline`**: Run either arbitrary custom `steps: [...]` JSON workflows (`browser_extract`, `wps_excel_write_verify`, `wps_word_write_verify`, `wps_export_pdf_verify`, `keil_build` with `{{title}}`/`{{body}}` templating) or 3 built-in verified presets (`web_to_excel_pdf`, `web_to_word_pdf`, `keil_to_word_pdf`). Enforces **100% full read-back verification**, **structural PDF verification** (`%PDF-`, `xref`/`startxref`, `/Type /Page`, binary stream), and **20ms foreground/cursor/clipboard integrity telemetry**.
* **8-bit PixelCrew HUD + 3-AI Group Chat + Live Quota Bar**: Floating pixel-art crew overlay (`Ctrl + Alt + B`) showing DeepSeek, GPT, and Antigravity with live `AiQuotaMonitor` fuel gauges and an expandable **paper-airplane 3-AI group chat** (`Ctrl + Alt + C` / `crew_chat` MCP tool).
* **Opt-in Mobile Remote PWA (`:18924`)**: Disabled by default. Supports **LAN** (single detected IPv4), **Cloudflare 5G HTTPS Tunnel** (`cloudflared` bound to `127.0.0.1`), and **Tailscale Permanent 5G Mode** (persistent token across reboots). Uses a separate scoped mobile token passed in `#token=...` with pre-auth header validation.

See **[docs/MOBILE_AND_PIPELINE.md](docs/MOBILE_AND_PIPELINE.md)** for architecture details, copy-paste `run_pipeline` JSON examples, and Mobile Remote setup.

---

## Quick Start (30 Seconds)

1. Download **`GhostStage-win-x64.zip`** from **[Releases](https://github.com/crh2007530/GhostStage/releases/latest)** (self-contained — **no .NET runtime install or VM required**), unzip to a clean path (e.g. `D:\GhostStage`), and double-click **`GhostStage.exe`**.
   > **Windows SmartScreen Notice**: Because GhostStage is an unsigned open-source single-file executable, Windows SmartScreen may show *"Windows protected your PC"*. Click **More info → Run anyway**, verify `SHA256SUMS.txt` from our public [GitHub Actions release build](.github/workflows/release.yml), or compile from source in one command below.
2. Double-click the **shield tray icon** → open **Control Center** → click **「一键赋能本机 AI」** to auto-detect and connect **Antigravity, OpenAI Codex, DeepSeek Harness, Cursor, and Claude Desktop** in one click.
3. Or add manually to any MCP client:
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

## Compatibility & Honest Boundaries

| Category | Status | Backend Channel | Notes |
| :--- | :---: | :--- | :--- |
| **Chrome / Edge Web Automation** | ✅ Silent & Stable | Persistent CDP Pool | Full DOM extract/click/form fill with 0 focus steal |
| **WPS Office (Word / Excel / PDF)** | ✅ Silent & Stable | Native COM + File Time Machine | 100% read-back & structural PDF verification |
| **Keil uVision5 / SolidWorks** | ✅ Silent & Stable | Headless CLI / Native COM | Verified `.hex` build & CAD automation |
| **Proteus 8.17 / Multisim / Notepad** | ✅ Verified E2E | UIA + Private Cursor / Message Injection | Tested blank RC circuit + 1kHz/2kHz scope capture |
| **Unknown Custom-Drawn Win32 Apps** | ⚠️ Best-Effort | Windows Offline OCR + AppMap Cache | Works without UIA nodes; DPI/version sensitivity may apply |
| **Anti-Cheat Games / Protected GPU UIs** | ❌ Not Supported | OS Kernel / Focus-Locked | Intentionally does not bypass anti-cheat or kernel protections |

### Global Hotkeys
* `Ctrl + Alt + G` — Stage active window into invisible background stage (prefers secondary/virtual monitor)
* `Ctrl + Alt + R` — Recall latest staged window to primary screen
* `Ctrl + Alt + P` — Toggle non-activating draggable/resizable PiP overlay
* `Ctrl + Alt + B` — Toggle 8-bit PixelCrew floating HUD
* `Ctrl + Alt + C` — Toggle embedded 3-AI paper-airplane group chat drawer
* `Ctrl + Alt + Esc` — **Global Emergency Panic Stop** (`423` lock, local-only unlock)

---

## 21 Built-in MCP Tools
`list_windows` · `stage_window` · `recall_window` · `inspect_window_uia` · `act_window` · `fast_act` · `computer_use` · `capture_staged_window` · `get_firewall_stats` · `smart_dispatch` · `browser_cdp` · `wps_excel` · `wps_word` · `solidworks` · `keil_build` · `proteus_control` · `reflex_engine` · `file_time_machine` · `task_progress` · `crew_chat` · `run_pipeline`

---

## Build from Source
```powershell
dotnet build GhostStage.csproj
dotnet publish GhostStage.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o dist
```
