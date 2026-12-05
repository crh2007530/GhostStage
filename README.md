<div align="center">

# GhostStage

### Run Windows AI Agents in the background without stealing your mouse & keyboard (MCP).

Automate desktop apps, Chrome/Edge, and Office/PDF workflows silently on **Windows 10/11 Home** — while you keep gaming, coding, or browsing uninterrupted.

[![Windows 10/11 Home & Pro](https://img.shields.io/badge/Windows-10%2F11_Home_%26_Pro-0078D6?logo=windows)](#)
[![.NET 9 Native](https://img.shields.io/badge/.NET-9.0_No_VM-512BD4?logo=dotnet)](#)
[![MCP Server](https://img.shields.io/badge/MCP-Stdio_%26_HTTP-F59E0B)](#)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[English](README.md) | [简体中文](README_ZH.md) | [**⬇ Download Single-File Release (Win x64)**](https://github.com/crh2007530/GhostStage/releases/latest)

<br/>

![GhostStage Demo — Foreground gaming/browsing while AI works in background](docs/assets/ghoststage-demo.gif)

<sub><b>15s Real Demo:</b> Foreground Aim Trainer &amp; video playback run at full speed, while AI agents drive Keil, Proteus, and Notepad → Word/PDF silently in the background PiP window — <b>0 mouse hijacks, 0 focus steals</b>.</sub>

</div>

---

## Quick Start (30 Seconds)

### 1. Download & Launch (Single-File Release)
Download **`GhostStage-win-x64.zip`** from [**Releases**](https://github.com/crh2007530/GhostStage/releases/latest) (self-contained — **no .NET runtime or VM required**), unzip to e.g. `D:\GhostStage`, and run **`GhostStage.exe`**.

> **SmartScreen Notice**: Unsigned open-source build. Click **More info → Run anyway**, verify `SHA256SUMS.txt` in [Releases](https://github.com/crh2007530/GhostStage/releases/latest), or build from source.
> **Shortcut**: Double-click the tray shield icon → click **「一键赋能本机 AI」** to auto-configure detected clients in 1 click, or paste the snippet below.

### 2. Copy-Paste MCP Config

<details open>
<summary><b>Claude Desktop</b> (<code>%APPDATA%\Claude\claude_desktop_config.json</code>)</summary>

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
<summary><b>Cursor</b> (<code>%USERPROFILE%\.cursor\mcp.json</code>)</summary>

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
<summary><b>Antigravity</b> (<code>%USERPROFILE%\.gemini\antigravity\mcp_config.json</code>)</summary>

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

*(Replace `D:/GhostStage/GhostStage.exe` with your actual unzipped path. Keep `GhostStage.exe` running in the system tray.)*

---

## Why GhostStage?

| Feature | Foreground Agents | VM / Microsoft UFO² | **GhostStage** |
| :--- | :---: | :---: | :---: |
| **Works on Windows 10/11 Home** | ✅ | ❌ (Pro + 32GB RAM) | **✅ Native .NET 9 (No VM)** |
| **Zero Mouse & Keyboard Hijack** | ❌ Steals cursor | ✅ | **✅ Background Stage + Focus Firewall** |
| **Uses Your Already-Logged-In Apps** | ✅ | ❌ Re-login inside VM | **✅ Direct Desktop / CDP / COM** |
| **Security & Emergency Stop** | ⚠️ Open | ⚠️ Local | **✅ NTFS-ACL Bearer Auth (`401`) + Panic Lock (`423`)** |

---

## Global Hotkeys

* `Ctrl + Alt + G` — Send active window to the invisible background stage
* `Ctrl + Alt + P` — Toggle non-activating live PiP preview window
* `Ctrl + Alt + R` — Recall latest staged window back to primary screen
* `Ctrl + Alt + Esc` — **Emergency Panic Stop** (halts automation, recalls windows, locks write routes)

---

<details>
<summary><b>More Capabilities, Architecture &amp; 21 MCP Tools (Click to expand)</b></summary>

### Highlights
* **Cross-App `run_pipeline`**: Declarative JSON workflows (`browser_extract`, `wps_excel_write_verify`, `wps_word_write_verify`, `wps_export_pdf_verify`, `keil_build`) with full read-back verification, PDF structural checks, and 20ms focus/cursor/clipboard integrity telemetry.
* **Zero-UIA Fallback + Local Reflex**: Built-in Windows Offline OCR + `AppMap` cache for custom-drawn Win32 apps, plus a ~2ms/frame local reflex engine (`reflex_engine`).
* **Multi-AI HUD & Mobile Remote (Optional)**: `Ctrl + Alt + B` / `C` for the 8-bit PixelCrew HUD + 3-AI group chat, and opt-in LAN / 5G HTTPS Mobile Remote (`docs/MOBILE_AND_PIPELINE.md` & Android APK).

### 21 Built-in MCP Tools
`list_windows` · `stage_window` · `recall_window` · `inspect_window_uia` · `act_window` · `fast_act` · `computer_use` · `capture_staged_window` · `get_firewall_stats` · `smart_dispatch` · `browser_cdp` · `wps_excel` · `wps_word` · `solidworks` · `keil_build` · `proteus_control` · `reflex_engine` · `file_time_machine` · `task_progress` · `crew_chat` · `run_pipeline`

### Compatibility
| Category | Status | Channel |
| :--- | :---: | :--- |
| **Chrome / Edge Web** | ✅ Silent & Stable | Persistent CDP Pool |
| **WPS Word / Excel / PDF** | ✅ Silent & Stable | Native COM + File Time Machine |
| **Keil uVision5 / SolidWorks / Proteus** | ✅ Verified | Headless CLI / COM / UIA |
| **Custom-Drawn Win32 Apps** | ⚠️ Best-Effort | Windows Offline OCR + AppMap |
| **Anti-Cheat Games / Kernel-Locked UIs** | ❌ Not Supported | Intentionally not bypassed |

### Build from Source
```powershell
dotnet build GhostStage.csproj
dotnet publish GhostStage.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o dist
```

</details>
