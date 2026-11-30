# SOLIDWORKS 原生零件验收配方

配方通过 SOLIDWORKS COM 连接已启动的指定实例。它在两个新零件中分别创建 35 × 15 mm 矩形草图，保存为 `first.SLDPRT` 和 `replay.SLDPRT`。每份文件都由 SOLIDWORKS 关闭后重开，检查完整文件路径和四条边的实际长度。

在普通 PowerShell 中，通过 `Run-SolidWorksSketch.ps1 -CompileOnly` 使用本机安装的 SOLIDWORKS 互操作程序集构建配方。执行时从启动测试进程的同一隔离环境调用脚本，传实际实例 PID 和已存在的新输出目录。可选 `-PartTemplate` 指向已安装的零件模板。脚本将 COM 实例 PID 和传入的 PID 逐一核对，避免修改其他实例。输出已有同名文件时，配方报告失败。

本机 SOLIDWORKS 2025 已完成两次原生保存与重开读回。隔离启动器仍在本机验证，暂未随通用 MCP 发布。
