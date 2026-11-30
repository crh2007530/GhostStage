# GhostStage 在 Windows x64 上运行 Multisim 分压工程

解压 ZIP 到本地目录，保留 `GhostStage.exe`、`adapters` 和许可文件的布局。ZIP 自带 .NET 运行时。工程工作流需要本机安装并激活 NI Multisim 14.3，使用默认的安装目录。GhostStage 包含自建的分压工程模板和读回工具。中文 Windows 11 24H2 及以上使用 NI 的 14.3 Patch 3 或更新维护版本，以获得 NI 官方的元件库修复。 [NI Patch 3](https://www.ni.com/en/support/documentation/supplemental/26/circuit-design-suite-14-3-patch-3-details.html)

在 MCP 客户端中配置解压目录的 `GhostStage.exe --mcp-stdio`。调用 `multisim_workflow`，输出根目录须已存在。

```json
{"action":"run_project_and_save","name":"divider","outputRoot":"C:/work"}
```

GhostStage 使用自带的 5 V 分压模板，在隔离桌面上由 Multisim 另存新的可编辑 `.ms14`，启动新实例重开，核对四个元件和三条导线。随后根据重开后的 NI 连接表、电阻值及文件中的电源参数构建仿真输入，用 NI XSPICE 报出 2.5 V。重跑使用同一个已保存的流程名，并生成独立的输出目录。

```json
{"action":"replay_project","name":"divider","outputRoot":"C:/work"}
```

## 干净环境验收

在新 Windows x64 机器或虚拟机中，安装和激活 NI Multisim。解压目标 ZIP 后，在登录的 Windows 用户会话里运行以下检查。证据目录应为新目录。检查使用与 MCP 一致的工作流逻辑，写入独立的步骤记录，采样前台和鼠标位置。

```powershell
$check = Start-Process -FilePath .\GhostStage.exe -ArgumentList '--verify-multisim-package C:\GhostStageAcceptance' -WindowStyle Hidden -Wait -PassThru
$check.ExitCode
Get-Content -LiteralPath C:\GhostStageAcceptance\acceptance.json
```

保留 ZIP 的 SHA-256、机器或 VM 的 Windows 版本和 NI 安装版本、`acceptance.json`、两个 `.ms14`、原生连接表和仿真日志。两轮均需通过生成、重开、2.5 V 读回及后台约束，才能按干净环境验收通过发布。
