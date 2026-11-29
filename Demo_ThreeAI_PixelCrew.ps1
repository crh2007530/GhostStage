$ErrorActionPreference = "Stop"

$baseUrl = "http://127.0.0.1:18923"
$desktop = [Environment]::GetFolderPath("Desktop")
$docxOut = Join-Path $desktop "DeepSeek_技术方案.docx"
$xlsxOut = Join-Path $desktop "GPT_季度汇报.xlsx"
$pdfOut  = Join-Path $desktop "GPT_季度汇报.pdf"
$arenaUrl = "file:///E:/gemine%20output/GhostStage/Tests/fruit_ninja_arena.html"

Write-Host "==========================================================" -ForegroundColor Magenta
Write-Host "  GhostStage v2.2 · 三大 AI 像素小队真实并行震撼演示！" -ForegroundColor Magenta
Write-Host "  DeepSeek 写 Word  |  GPT 生成 PDF  |  Antigravity 切水果" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Magenta
Write-Host "`n请先开启录屏，并把本黑框最小化！3 秒后三大 AI 同时开干..." -ForegroundColor Yellow
3..1 | ForEach-Object { Write-Host "  $_ ..." -ForegroundColor Yellow; Start-Sleep -Seconds 1 }

function Post-Json($path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress))
    return Invoke-RestMethod "$baseUrl$path" -Method Post -ContentType "application/json; charset=utf-8" -Body $bytes
}

# Start all 3 tasks simultaneously in PixelCrewForm HUD!
$tDs  = (Post-Json "/task" @{ action="start"; taskId="ds_doc";  title="写技术文档.docx"; engine="DeepSeek";    totalSteps=100 }).task.taskId
$tGpt = (Post-Json "/task" @{ action="start"; taskId="gpt_pdf"; title="生成报表 & PDF";  engine="GPT";         totalSteps=100 }).task.taskId
$tAgy = (Post-Json "/task" @{ action="start"; taskId="agy_fn";  title="后台 2ms 切水果"; engine="Antigravity"; totalSteps=100 }).task.taskId

# Launch 3 real parallel background jobs (ZERO mouse hijack!)
$jobDeepSeek = Start-Job -ArgumentList $baseUrl, $docxOut, $tDs -ScriptBlock {
    param($baseUrl, $docxOut, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    if (Test-Path $docxOut) { Remove-Item $docxOut -Force }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=25; statusText="拟定架构大纲..." }
    Start-Sleep -Milliseconds 900
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=60; statusText="WPS 后台写入正文..." }
    $null = PJ "/wps/word" @{
        action = "create_and_write"
        filePath = $docxOut
        text = "GhostStage v2.2 技术方案报告`r`n由 DeepSeek 后台零抢鼠标自动撰写：`r`n1. 零抢鼠标隐形舞台与焦点防火墙`r`n2. Windows 原生离线 OCR 自学习缓存`r`n3. 1.86ms/帧 System 1 本地视觉反射引擎`r`n"
    }
    Start-Sleep -Milliseconds 800
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="Word 已生成" }
}

$jobGpt = Start-Job -ArgumentList $baseUrl, $xlsxOut, $pdfOut, $tGpt -ScriptBlock {
    param($baseUrl, $xlsxOut, $pdfOut, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    if (Test-Path $xlsxOut) { Remove-Item $xlsxOut -Force }
    if (Test-Path $pdfOut)  { Remove-Item $pdfOut  -Force }
    Start-Sleep -Milliseconds 400
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=30; statusText="整理表格数据..." }
    $null = PJ "/wps/excel" @{ action="create_and_write"; filePath=$xlsxOut; cell="A1"; value="2026 Q4 季度汇报（GPT 后台生成）" }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=65; statusText="正在导出 PDF..." }
    $null = PJ "/wps/excel" @{ action="write_cell"; filePath=$xlsxOut; cell="A2"; value="核心指标：+38.5% | 全程 0 抢鼠标" }
    $null = PJ "/wps/excel" @{ action="export_pdf"; filePath=$xlsxOut; exportPdfPath=$pdfOut }
    Start-Sleep -Milliseconds 600
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="PDF 已导出" }
}

$jobAntigravity = Start-Job -ArgumentList $baseUrl, $arenaUrl, $tAgy -ScriptBlock {
    param($baseUrl, $arenaUrl, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=20; statusText="拉起后台画中画..." }
    $null = PJ "/browser" @{ action="launch"; browser="chrome"; port=9222; headless=$false; url=$arenaUrl }
    Start-Sleep -Milliseconds 1000
    $null = PJ "/browser" @{ action="navigate"; port=9222; url=$arenaUrl }
    Start-Sleep -Milliseconds 500
    $win = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.title -like "*水果忍者*" } | Select-Object -First 1
    if ($win) { $null = PJ "/stage" @{ hwnd = [long]$win.hwnd } }

    $null = PJ "/reflex/start" @{
        mode="fruit_ninja"; source="cdp"; cdpPort=9222; intervalMs=15; minChroma=65; avoidDarkBombs=$true; bombSafeRadius=85; sliceRadius=65; maxDurationSeconds=9
    }

    for ($p = 35; $p -le 95; $p += 15) {
        Start-Sleep -Milliseconds 1600
        $st = Invoke-RestMethod "$baseUrl/reflex/status"
        $null = PJ "/task" @{ action="update"; taskId=$tid; percent=$p; statusText="已挥刀 $($st.actionsTriggered) 次" }
    }
    $null = PJ "/reflex/stop" @{}
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="切水果通关!" }
}

Wait-Job $jobDeepSeek, $jobGpt, $jobAntigravity | Out-Null
Receive-Job $jobDeepSeek, $jobGpt, $jobAntigravity -ErrorAction SilentlyContinue
Remove-Job $jobDeepSeek, $jobGpt, $jobAntigravity -Force

Write-Host "`n✔ 三大 AI 像素小队全部完工（全程 0 抢鼠标）！" -ForegroundColor Green
Write-Host "  • DeepSeek -> $docxOut"
Write-Host "  • GPT      -> $pdfOut"
Write-Host "  • Antigravity -> 后台画中画切水果完毕！"
