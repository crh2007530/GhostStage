$ErrorActionPreference = "Stop"

$baseUrl = "http://127.0.0.1:18923"
$desktop = [Environment]::GetFolderPath("Desktop")
$docxOut = Join-Path $desktop "DeepSeek_技术方案.docx"
$xlsxOut = Join-Path $desktop "GPT_季度汇报.xlsx"
$pdfOut  = Join-Path $desktop "GPT_季度汇报.pdf"
$h4399Url = "https://h.4399.com/"

function Post-Json($path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress))
    return Invoke-RestMethod "$baseUrl$path" -Method Post -ContentType "application/json; charset=utf-8" -Body $bytes
}

Write-Host "==============================================================" -ForegroundColor Magenta
Write-Host "  GhostStage v2.2 · 真 4399 官网切水果 + 三大 AI 像素小队演示" -ForegroundColor Magenta
Write-Host "==============================================================" -ForegroundColor Magenta

# 1. Launch / reuse CDP Chrome on port 9222 opening 4399 H5 official site
Write-Host "`n[步骤 1] 正在用 GhostStage CDP 打开 4399 H5 官方专区..." -ForegroundColor Cyan
$null = Post-Json "/browser" @{ action="launch"; browser="chrome"; port=9222; headless=$false; url=$h4399Url }
Start-Sleep -Milliseconds 800
$tabs = (Post-Json "/browser" @{ action="list_tabs"; port=9222 }).tabs
if (-not ($tabs | Where-Object { $_.url -like "*4399*" })) {
    $null = Post-Json "/browser" @{ action="navigate"; port=9222; url=$h4399Url }
}

Write-Host "`n[步骤 2] 请在刚刚弹出的 Chrome 里：" -ForegroundColor Yellow
Write-Host "  1. 搜一个「切水果 / 水果忍者」H5 小游戏并点进去；" -ForegroundColor Yellow
Write-Host "  2. 关掉开屏广告，停在游戏开始画面（或刚点开始）；" -ForegroundColor Yellow
Write-Host "  3. 打开你的录屏软件，然后回到这里按一下【回车键】，立刻把黑框最小化！" -ForegroundColor Green
Read-Host "`n准备好后按回车开演"

# Pick the active 4399 tab & stage Chrome into PiP!
$tabs = (Post-Json "/browser" @{ action="list_tabs"; port=9222 }).tabs
$gameTab = $tabs | Where-Object { $_.url -like "*4399*" } | Select-Object -First 1
if (-not $gameTab) { $gameTab = $tabs[0] }
$tabId = $gameTab.id

$chromeWin = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.processName -eq "chrome" -and $_.title -like "*4399*" } | Select-Object -First 1
if (-not $chromeWin) {
    $chromeWin = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.processName -eq "chrome" } | Select-Object -First 1
}
if ($chromeWin) {
    $null = Post-Json "/stage" @{ hwnd = [long]$chromeWin.hwnd }
}

# Start all 3 AI pixel characters simultaneously!
$tDs  = (Post-Json "/task" @{ action="start"; taskId="ds_doc";  title="写技术文档.docx"; engine="DeepSeek";    totalSteps=100 }).task.taskId
$tGpt = (Post-Json "/task" @{ action="start"; taskId="gpt_pdf"; title="生成报表 & PDF";  engine="GPT";         totalSteps=100 }).task.taskId
$tAgy = (Post-Json "/task" @{ action="start"; taskId="agy_4399"; title="4399 后台切水果"; engine="Antigravity"; totalSteps=100 }).task.taskId

$jobDeepSeek = Start-Job -ArgumentList $baseUrl, $docxOut, $tDs -ScriptBlock {
    param($baseUrl, $docxOut, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    if (Test-Path $docxOut) { Remove-Item $docxOut -Force }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=30; statusText="拟定方案大纲..." }
    Start-Sleep -Milliseconds 1200
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=65; statusText="WPS 后台写入正文..." }
    $null = PJ "/wps/word" @{
        action = "create_and_write"
        filePath = $docxOut
        text = "GhostStage v2.2 真实并行实战报告`r`n由 DeepSeek 在后台零抢鼠标自动撰写。`r`n此时 GPT 正在导出 PDF，反重力正在 4399 后台切水果！`r`n"
    }
    Start-Sleep -Milliseconds 1000
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="Word 已生成" }
}

$jobGpt = Start-Job -ArgumentList $baseUrl, $xlsxOut, $pdfOut, $tGpt -ScriptBlock {
    param($baseUrl, $xlsxOut, $pdfOut, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    if (Test-Path $xlsxOut) { Remove-Item $xlsxOut -Force }
    if (Test-Path $pdfOut)  { Remove-Item $pdfOut  -Force }
    Start-Sleep -Milliseconds 600
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=35; statusText="后台整理报表..." }
    $null = PJ "/wps/excel" @{ action="create_and_write"; filePath=$xlsxOut; cell="A1"; value="2026 Q4 季度汇报（GPT 后台生成）" }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=70; statusText="静默导出 PDF..." }
    $null = PJ "/wps/excel" @{ action="write_cell"; filePath=$xlsxOut; cell="A2"; value="全程 0 抢鼠标 · 同步 4399 后台切水果" }
    $null = PJ "/wps/excel" @{ action="export_pdf"; filePath=$xlsxOut; exportPdfPath=$pdfOut }
    Start-Sleep -Milliseconds 900
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="PDF 已导出" }
}

$jobAntigravity = Start-Job -ArgumentList $baseUrl, $tabId, $tAgy -ScriptBlock {
    param($baseUrl, $tabId, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }
    $null = PJ "/task" @{ action="update"; taskId=$tid; percent=15; statusText="锁定 4399 画布..." }

    # minChroma=80 filters out wooden 4399 background, locking onto bright colorful fruits only
    $null = PJ "/reflex/start" @{
        mode = "fruit_ninja"
        source = "cdp"
        cdpPort = 9222
        tabId = $tabId
        intervalMs = 15
        minChroma = 80
        avoidDarkBombs = $true
        bombSafeRadius = 85
        sliceRadius = 70
        maxDurationSeconds = 16
    }

    for ($p = 25; $p -le 95; $p += 14) {
        Start-Sleep -Milliseconds 2200
        $st = Invoke-RestMethod "$baseUrl/reflex/status"
        $null = PJ "/task" @{ action="update"; taskId=$tid; percent=$p; statusText="4399 挥刀 $($st.actionsTriggered) 次" }
    }
    $null = PJ "/reflex/stop" @{}
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="4399 切水果完成!" }
}

Wait-Job $jobDeepSeek, $jobGpt, $jobAntigravity | Out-Null
Receive-Job $jobDeepSeek, $jobGpt, $jobAntigravity -ErrorAction SilentlyContinue
Remove-Job $jobDeepSeek, $jobGpt, $jobAntigravity -Force

Write-Host "`n✔ 真 4399 + 三大 AI 像素小队演示全部完成！" -ForegroundColor Green
Write-Host "  • DeepSeek -> $docxOut"
Write-Host "  • GPT      -> $pdfOut"
Write-Host "  • Antigravity -> 真 4399 后台切水果完成！（按 Ctrl+Alt+R 可召回浏览器）"
