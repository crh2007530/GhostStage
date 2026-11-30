# 后台工作流

从 MCP 调用 `discover_apps`。它通过注册表、开始菜单、桌面快捷方式和可见窗口发现软件，返回可优先尝试的工具和当前窗口句柄。带 `filter` 可以按软件名或应用 ID 查找。传 `scanPortable: true` 时还会在固定磁盘和用户程序目录按限时与深度扫描可执行文件元数据。便携候选可能含辅助程序，扫描达到上限时返回 `portableScanTruncated`。传 `probeOpenWindows: true` 可只读检查已打开窗口的控件能力，返回模式列表，省略控件内容。

传 `resolveLaunchers: true` 可加查当前用户的应用包清单和开始菜单、桌面快捷方式。对于 MSI 注册的快捷方式，读取已安装组件路径。结果 `availability` 区分实际程序、仅有应用激活标识和不可读取的注册目标。此过程不启动目标应用。

浏览器、WPS、SolidWorks、Blender 和 Proteus 可以优先尝试软件专用工具。通过 `smart_dispatch` 调用时默认拒绝截图和坐标指令，找不到接口会返回原因。已有的视觉调用可以显式设置 `allowVisual: true`。

## 接入清单之外的软件

打开要操作的应用，用 `list_windows` 找到目标窗口，然后调用 `prepare_window`，例如 `{"hwnd":12345}`。它直接读取 Windows 控件或复用该窗口的本地索引，返回可用动作、控件编号和选择器。切换页面、打开对话框或调整布局后，可传 `refresh: true` 重扫当前窗口。该调用只读取指定窗口并更新本地索引，保持当前前台窗口和鼠标位置。

| 返回状态 | 意义 |
|---|---|
| `controls_available` | 可以尝试列出的控件动作。托管窗口后，在 `ui_workflow` 中传入 `profile` 和控件编号，并用 `expect` 回读验证结果。 |
| `native_menu_inventory_only` | 能发现原生菜单编号。是否可执行需要验证应用接口。 |
| `no_semantic_controls_observed` | 在当前页面和扫描范围内未发现语义动作。可检查另一个对话框，或走应用的 COM、CLI、脚本接口或工程格式。 |

`prepare_window` 的候选动作来自系统公布的控件模式，`verified` 保持 `false`。使用 `run_and_save` 验证并保存步骤后，再通过 `replay` 重跑。返回最多 40 个候选动作控件，完整索引可用 `query_window_control_profile` 分页查找。`coveragePartial` 提示扫描范围是否存在缺口。软件自绘画布若没有公开控件或原生接口，通用入口只能报告当前能力。

## 扫描按钮和菜单

调用 `scan_window_controls` 并传入窗口整数 `hwnd`。结果包括 UI Automation 原始树中的层级、名称、AutomationId、控件类型、可用操作模式、启用和离屏状态，以及原生 Win32 菜单的层级和命令 ID。扫描省略输入值，对密码控件省略名称、ID 和位置。`duplicateIds` 和 `duplicateNameSelectors` 标出在本次结果中匹配不唯一的选择器。`truncated`、`reachedLimits`、`providerErrors` 和 `foreignSubtrees` 标出可见的扫描缺口。允许用 `maxDepth` 和 `maxNodes` 调整扫描上限。

扫描返回控件相对窗口的 `bounds`，使用物理像素，输入值仍省略。传 `saveProfile: "order-demo"` 可将位置、操作模式和选择器写到当前用户的 `GhostStage/control-profiles`。用 `query_window_control_profile` 传 `profile`、可选的 `query` 或 `controlId` 查找记录。这一步直接查本地索引。窗口和应用版本改变后，位置可能需要重扫。

`ui_workflow` 可以接收 `profile: "order-demo"` 和 `target: {"controlId": 12}`，同样可以用控件编号填写 `expect.target`。执行前会转换成精确选择器，再匹配当前窗口中的实际控件。应用版本、窗口身份或选择器变化时会提示重扫。保存的工作流包含选择器，位置只用于核对布局。控件 ID 是当前索引里的编号，适用于生成它的索引。

隔离桌面上的控件可由运行在同一桌面的 GhostStage 进程扫描。调用 `GhostStage.exe --scan-window-controls-json <hwnd> <新 JSON 文件绝对路径> <索引名>`。该入口只执行一次扫描与保存。

扫描只读当前窗口的数据。应用可能只在菜单展开时创建项目，也可能把整块画布画成一个没有子控件的容器。出现这种情况时，需要应用自己的接口或可编辑工程格式。原生菜单命令 ID 用于发现能力，扫描工具本身不发送命令。

软件关闭时，可以用 `scan_app_resources` 传入本机 `.exe`、`.dll`、`.mui` 或 `.cpl` 的绝对 `path`。工具把文件作为 Win32 资源读取，列出编译时定义的菜单层级、命令 ID 和对话框里的按钮等控件，包括资源编号。Qt、Electron 和自绘界面可能没有这类资源。静态结果用于发现控件，实际执行仍需通过可验证的软件接口或已托管窗口。

## 保存和重跑控件步骤

先把窗口交给 GhostStage 托管，再使用 `ui_workflow`。以下 ID 来自一个 WinForms 验证窗口，实际使用时替换为目标窗口读到的 ID。

```json
{
  "action": "run_and_save",
  "name": "order-confirmation",
  "hwnd": 12345,
  "steps": [
    {"action":"set_value","target":{"automationId":"orderInput"},"text":"GS-027"},
    {"action":"invoke","target":{"automationId":"commitOrder"},
     "expect":{"target":{"automationId":"orderResult"},"property":"value","value":"saved:GS-027"}}
  ]
}
```

步骤全部通过后才保存。再次运行时传 `{"action":"replay","name":"order-confirmation","hwnd":12345}`。窗口句柄每次从当前窗口列表获取。没有 AutomationId 的控件可以提供准确的 `name` 和 `controlType`。支持输入、调用、切换、选中、展开、收起、调数值、滚动和等待结果。控件歧义、应用取得前台或结果验证失败时会停止。工作流不会使用截图、坐标输入或物理键鼠。配方保存在当前用户的本地目录，其中包含传入的表单值。

## 直接处理本地文件

`file_automation` 支持 `zip_files`、`resize_image`、`video_to_mp4`。分别通过 ZIP 条目散列、图片尺寸和视频解码验证结果。视频使用电脑已有的 FFmpeg。传 `saveAs` 可记住一条已验收操作，再用 `replay`、`name` 和一个新的 `output` 输出到另一份文件。输出位置需要存在，已有文件会保留。

## Proteus RC 仿真

调用 `proteus_control` 的 `run_rc_workflow`。传 `rebuild: true` 从空白工程落件和接线。默认优先复用已经验证的原理图，每次重新跑两组实际仿真。见 [Proteus 适配器](../adapters/proteus-rc/README.md)。

## 应用原生工程

- `multisim_workflow` 的 `run_project_and_save` 在后台写入可编辑 `.ms14` 的器件和连线，由 NI Multisim 14.3 保存并在新实例重开。它读取原生连接表和电阻值，校验保存的电源参数与 3 条导线，再把重开工程的连接关系交给 NI XSPICE 求直流工作点。读回 5 V 和 2.5 V 后才保存配方。用 `{"action":"replay_project","name":"divider-check","outputRoot":"C:/work"}` 重跑到独立目录。原有 `run_and_save` 和 `replay` 提供仅网表的验收。工程模式使用发布包自带的分压模板和文件读回工具。支持的 Multisim 版本、MCP 配置与验收步骤见 [Multisim 发布说明](MULTISIM_RELEASE.md)。 [NI 连接表接口](https://www.ni.com/docs/en-US/bundle/multisim/page/topics/reportnetlist.html) · [NI XSPICE 接口](https://www.ni.com/docs/en-US/bundle/multisim/page/topics/docommandline.html)

- `office_document_workflow` 使用 Microsoft Office 的 COM 接口后台生成和验证样例。传入 `{"action":"run_and_save","app":"excel","name":"orders-check","output":"C:/work/orders.xlsx"}`。Excel 核对公式和计算值，Word 核对两段文字和标题格式，PowerPoint 核对两页幻灯片及文本。各文件由原应用保存、关闭并以只读方式重新打开。验收后保存本机步骤，用 `{"action":"replay","name":"orders-check","output":"C:/work/orders-rerun.xlsx"}` 写入另一份文件。已有同应用实例时会保留该实例并拒绝任务。

- `native_recipe` 通过 `recipe` 选择 `git`、`node`、`python`、`windows_tar`、`seven_zip`、`ffmpeg_audio` 或 `gowin_synthesis`，并传入对应 `executable` 绝对路径及已存在的 `outputRoot`。每次建立独立工作目录并验证输出。Git 写入并读回对象。Node.js 和 Python 写入并读回结构化结果。Windows tar 和 7-Zip 创建归档并逐字节读回条目。FFmpeg 裁切并重采样测试音频，检查样本数和频率。Gowin 生成并检查真实综合网表与报告。

- Blender 的 `blender_workflow` 接受 `action: "verify_scene"`、已安装的 `blender.exe` 的绝对路径 `executable` 和新的 `.blend` 绝对路径 `output`。它通过 Blender 后台 Python 保存并重新读取场景，检查网格、材质和两个动画关键帧。重跑同一配方时提供新的 `output`。
- VS Code 配方 `adapters/vscode/verify_snippet.py` 在两个独立测试配置中，通过官方 CLI 安装本地文本片段扩展，分别检查扩展版本并回读片段内容。
- ModelSim 配方 `adapters/modelsim/verify_simulation.ps1` 通过 `vlib`、`vlog` 和 `vsim -c` 测试编译和仿真。只有仿真返回预期计数值时才标记通过。运行时授权缺失会报告 `license_unavailable`。
- SOLIDWORKS 2025 配方通过 COM 创建、保存并重开两份零件，读回 35 × 15 mm 矩形的四条实际边长。脚本附着到指定的隔离实例。 [SOLIDWORKS 配方](../adapters/solidworks-sketch/README.md)
- 剪映草稿配方 `adapters/jianying-draft/create_timeline.py` 使用本地 Python 及 `pyJianYingDraft==0.3.1`。传入一个已存在的测试目录、新草稿名和两个至少两秒的视频。它生成草稿文件并回读两段视频和字幕的时间点。剪映 11.7 的草稿查询接口要求客户端运行时授权。隔离桌面测试期间，剪映另起了子进程，目标进程没有可扫描的窗口，并且观察到前台句柄改变。自动启动未接入 GhostStage，客户端载入仍需验证。

剪映 11.7 安装中的原生渲染桥已在受控隔离实例中完成连接。该桥会要求剪映提供当前登录主体，再把指定草稿交给剪映自身的引擎重新读取和导出。当前测试安装未返回登录主体，原生重开验收停在这一步。测试配方只对独立草稿目录执行，验证用桥接描述文件随运行结束清除。 [原生桥协议参考](https://github.com/risingjerry/jianying-agent-cli/blob/main/docs/BRIDGE.md)
- `adapters/photoshop/verify_canvas.jsx` 是 Photoshop 自己的脚本引擎可执行的验收配方，目标为生成并重开新 PSD，检查图层和像素。本机原有 COM 注册指向已找不到的 `Photoshop.exe`，这条配方尚未通过 Photoshop 实测。
