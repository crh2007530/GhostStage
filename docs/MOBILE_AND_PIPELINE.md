# GhostStage v3.3.0 — Mobile Remote PWA & Declarative `run_pipeline` Guide

This guide covers the **v3.3.0 architecture**, copy-paste examples for **custom `run_pipeline` workflows**, and **opt-in Mobile Remote PWA** setup (LAN, Cloudflare 5G HTTPS Tunnel, and Tailscale Permanent Mode).

---

## Architecture Overview

```mermaid
flowchart LR
    subgraph Clients["AI & Mobile Clients"]
        MCP["MCP Clients\n(Antigravity / Codex / Claude / Cursor)"]
        PWA["Mobile Remote PWA\n(Phone Browser / Home Screen App)"]
    end

    subgraph Security["Local Zero-Trust Gate"]
        API["LocalApiServer (127.0.0.1:18923)\n401 Atomic NTFS-ACL Bearer · 403 CSRF · 423 Panic"]
        MOB["MobileRemoteServer (:18924, Opt-in)\nScoped #token · Pre-Auth Gate · 16-Conn Limit"]
    end

    subgraph Orchestration["Verification & HUD"]
        PIPE["WorkflowPipelineEngine (run_pipeline)\nCustom steps + 3 Presets + 20ms Telemetry"]
        HUD["8-bit PixelCrew HUD\n3-AI Paper-Airplane Chat + Live Quota Bar"]
    end

    subgraph Backends["Zero-Hijack Execution Backends"]
        CDP["BrowserCdpEngine (Chrome/Edge CDP)"]
        WPS["WpsComEngine (Excel/Word + PDF Export)"]
        EMB["EmbeddedEngine (Keil CLI + Proteus UIA)"]
    end

    MCP -->|stdio / HTTP| API
    PWA -->|LAN / Cloudflare HTTPS / Tailscale| MOB
    MOB -->|Local Dispatch| API
    API --> PIPE
    API --> HUD
    PIPE --> CDP
    PIPE --> WPS
    PIPE --> EMB
```

---

## 1. Universal Declarative `run_pipeline`

The `run_pipeline` MCP tool supports **two modes**:
1. **Custom declarative `steps: [...]` array**: Compose `browser_extract`, `wps_excel_write_verify`, `wps_word_write_verify`, `wps_export_pdf_verify`, and `keil_build` in any order with `{{variable}}` templating.
2. **3 Built-in Flagship Presets**: `web_to_excel_pdf`, `web_to_word_pdf`, `keil_to_word_pdf`.

Every run enforces:
* **20ms Desktop Integrity Telemetry**: Samples `GetForegroundWindow()`, `GetCursorPos()`, and `GetClipboardSequenceNumber()` every 20ms. Any unexpected foreground switch or clipboard mutation marks `integrityPassed: false` and fails `ok`.
* **100% Read-Back Verification**: Reads back every written Excel cell or normalized Word document text to confirm exact equality.
* **Structural PDF Verification**: Checks `%PDF-`, `xref`/`startxref`, real `N 0 obj ... /Type /Page ... endobj`, and binary stream payload.
* **Mid-Run Panic Stop**: Checked inside and between every step (`Ctrl + Alt + Esc` or `POST /panic`).

### Available Step Types & Template Variables

| Step `type` | Key Parameters | Outputs / Variables Populated |
| :--- | :--- | :--- |
| `browser_extract` | `url`, `cdpPort` (default `9226`), `headless` (default `true`) | `{{title}}`, `{{body}}`, extracted table rows |
| `wps_excel_write_verify` | `filePath`, `cells` (`{"A1": "..."}`), `includeExtractedRows` (`bool`) | `{{lastExcel}}` |
| `wps_word_write_verify` | `filePath`, `text` (supports `{{title}}`, `{{body}}`, `{{keilErrors}}`) | `{{lastWord}}` |
| `wps_export_pdf_verify` | `sourceType` (`"word"` \| `"excel"`), `sourcePath`, `pdfPath` | Verified PDF artifact |
| `keil_build` | `projectPath` | `{{keilErrors}}`, `{{keilWarnings}}` |

Built-in variables: `{{outputDir}}`, `{{date}}` (`yyyy-MM-dd`), `{{timestamp}}` (`HHmmss`).

### Copy-Paste Example A: Custom `steps` (Web → Excel + PDF)

```json
{
  "name": "custom_web_metrics_to_pdf",
  "outputDir": "E:/gemine output/GhostStage/reports",
  "steps": [
    {
      "type": "browser_extract",
      "url": "https://example.com",
      "cdpPort": 9226,
      "headless": true
    },
    {
      "type": "wps_excel_write_verify",
      "filePath": "{{outputDir}}/Metrics_{{date}}.xlsx",
      "cells": {
        "A1": "{{title}}",
        "B1": "Generated {{date}} {{timestamp}}"
      },
      "includeExtractedRows": true
    },
    {
      "type": "wps_export_pdf_verify",
      "sourceType": "excel",
      "sourcePath": "{{lastExcel}}",
      "pdfPath": "{{outputDir}}/Metrics_{{date}}.pdf"
    }
  ]
}
```

### Copy-Paste Example B: Custom `steps` (Keil Build → Word Summary → PDF)

```json
{
  "name": "firmware_build_report",
  "outputDir": "E:/gemine output/GhostStage/reports",
  "steps": [
    {
      "type": "keil_build",
      "projectPath": "C:/Projects/STM32Demo/Project.uvprojx"
    },
    {
      "type": "wps_word_write_verify",
      "filePath": "{{outputDir}}/BuildReport_{{date}}.docx",
      "text": "Firmware Build Report ({{date}})\r\nErrors: {{keilErrors}}\r\nWarnings: {{keilWarnings}}"
    },
    {
      "type": "wps_export_pdf_verify",
      "sourceType": "word",
      "sourcePath": "{{lastWord}}",
      "pdfPath": "{{outputDir}}/BuildReport_{{date}}.pdf"
    }
  ]
}
```

### Copy-Paste Example C: Built-in Preset

```json
{
  "preset": "web_to_word_pdf",
  "url": "https://example.com",
  "outputDir": "E:/gemine output/GhostStage/reports",
  "cdpPort": 9226,
  "headless": true
}
```

---

## 2. Opt-in Mobile Remote PWA (`:18924`)

Mobile Remote is **OFF by default** so GhostStage exposes zero network surface until you explicitly enable it from the **system tray menu**.

### Security Properties
* **Scoped Mobile Token**: Generates a separate random token for the phone (never exposes your desktop `LocalAuthToken`).
* **URL Hash Fragment (`#token=...`)**: The token is kept in the URL fragment, so it is never sent in HTTP request lines or proxy access logs.
* **Pre-Auth & Resource Guards**: Validates the `Authorization: Bearer` header before reading any request body, enforces a `SemaphoreSlim(16)` concurrency limit and 5-second read timeout, and respects the **local-only Panic Stop** (`423 Locked`).

### Mode 1: Same-Wi-Fi LAN Mode
1. Right-click the GhostStage **tray icon** → click **开启手机远程 (局域网)** (Enable Mobile Remote - LAN).
2. GhostStage binds strictly to your single detected LAN IPv4 interface on port `18924` (`http://<LAN_IP>:18924/#token=...`) and copies the URL to your clipboard.
3. Open the URL on your phone browser and tap **Add to Home Screen** to use it as a full-screen PWA.

### Mode 2: Cloudflare 5G HTTPS Tunnel (No Same-Wi-Fi Required)
1. Install `cloudflared` once on Windows:
   ```powershell
   winget install Cloudflare.cloudflared
   ```
2. Right-click the GhostStage **tray icon** → click **开启公网 5G 远程群聊 (出门免同WiFi · HTTPS加密)**.
3. GhostStage binds locally to `127.0.0.1:18924` (so traffic enters *only* through the encrypted tunnel) and launches `cloudflared tunnel --no-autoupdate --url http://127.0.0.1:18924`.
4. Within 3–8 seconds, your `https://<random>.trycloudflare.com/#token=...` URL is copied to the clipboard for 4G/5G access.

### Mode 3: Tailscale Permanent 5G Mode (Survives PC Reboots)
1. Install [Tailscale](https://tailscale.com/download) on both your Windows PC and your phone, and sign in to the same account.
2. Right-click the GhostStage **tray icon** → click **开启 Tailscale 永久 5G 远程 (`<100.x.y.z>:18924` · 重启免重连)**.
3. GhostStage binds to your Tailscale IP with a **persistent mobile token**, so the URL and token stay identical across PC reboots.
4. Open the copied URL in your phone browser and **Add to Home Screen** for permanent one-tap 5G access.
