$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$baseUrl  = "http://127.0.0.1:18923"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir   = Join-Path $scriptDir "logs"
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir | Out-Null }

$desktop  = [Environment]::GetFolderPath("Desktop")
$docxOut  = Join-Path $desktop "DeepSeek_技术方案.docx"
$xlsxOut  = Join-Path $desktop "GPT_季度汇报.xlsx"
$pdfOut   = Join-Path $desktop "GPT_季度汇报.pdf"
$h4399Url = "https://h.4399.com/"

function Post-Json($path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress))
    return Invoke-RestMethod "$baseUrl$path" -Method Post -ContentType "application/json; charset=utf-8" -Body $bytes
}

Write-Host "===================================================================" -ForegroundColor Magenta
Write-Host "  GhostStage v2.2 · 真三大 AI 并行实战一键启动器" -ForegroundColor Magenta
Write-Host "  [1] 真 DeepSeek (dsh headless)  -> 后台 WPS 写 Word 技术方案" -ForegroundColor Cyan
Write-Host "  [2] 真 GPT (Codex CLI + MCP)    -> 后台 WPS 做报表 & 导出 PDF" -ForegroundColor Green
Write-Host "  [3] 真 Antigravity (Reflex CDP) -> 4399 官网后台切水果" -ForegroundColor Yellow
Write-Host "===================================================================" -ForegroundColor Magenta

# 0. Ensure GhostStage daemon is alive
try {
    $null = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2
    Write-Host "`n[就绪] GhostStage 后台服务运行正常 ($baseUrl)" -ForegroundColor Green
} catch {
    $exe = Join-Path $scriptDir "dist\GhostStage.exe"
    if (Test-Path $exe) {
        Write-Host "`n[启动] 未检测到 GhostStage，正在启动 $exe ..." -ForegroundColor Yellow
        Start-Process $exe
        Start-Sleep -Seconds 3
    } else {
        Write-Host "`n[错误] 未检测到 GhostStage，请先手动双击 dist\GhostStage.exe！" -ForegroundColor Red
        exit 1
    }
}

# Locate real CLIs
$codexCmd = (Get-Command codex -ErrorAction SilentlyContinue).Source
if (-not $codexCmd) {
    $codexApp = Get-ChildItem "C:\Program Files\WindowsApps\OpenAI.Codex_*\app\resources\codex.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($codexApp) { $codexCmd = $codexApp.FullName }
}

$dshJs = (Get-ChildItem "$env:LOCALAPPDATA\npm-cache\_npx\*\node_modules\@deepseek-ai\dsh\lib\bin.js" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
$dshCmd = (Get-Command dsh -ErrorAction SilentlyContinue).Source
if (-not $dshJs -and -not $dshCmd) {
    $dshNpx = Get-ChildItem "$env:LOCALAPPDATA\npm-cache\_npx\*\node_modules\.bin\dsh.cmd" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($dshNpx) { $dshCmd = $dshNpx.FullName }
}

Write-Host "  • DeepSeek CLI : $(if ($dshJs) { "node $dshJs" } elseif ($dshCmd) { $dshCmd } else { 'npx @deepseek-ai/dsh (fallback)' })" -ForegroundColor DarkGray
Write-Host "  • Codex CLI    : $(if ($codexCmd) { "$codexCmd (-m gpt-6.1-sol)" } else { '未找到 codex!' })" -ForegroundColor DarkGray

if (-not $codexCmd) {
    Write-Host "`n[警告] 未在系统中找到 codex CLI，请确认 Codex 已安装并在 PATH 中。" -ForegroundColor Red
}

# 1. Open 4399 H5 via GhostStage CDP Chrome (port 9222)
Write-Host "`n[步骤 1] 正在用 GhostStage CDP 打开 4399 H5 官方专区..." -ForegroundColor Cyan
$null = Post-Json "/browser" @{ action="launch"; browser="chrome"; port=9222; headless=$false; url=$h4399Url }
Start-Sleep -Milliseconds 900
$tabs = (Post-Json "/browser" @{ action="list_tabs"; port=9222 }).tabs
if (-not ($tabs | Where-Object { $_.url -like "*4399*" })) {
    $null = Post-Json "/browser" @{ action="navigate"; port=9222; url=$h4399Url }
}

Write-Host "`n[步骤 2] 录屏前准备（只需 10 秒）：" -ForegroundColor Yellow
Write-Host "  1. 在刚弹出的 Chrome 里搜「切水果」，点进游戏并关掉广告，停在游戏开始界面；" -ForegroundColor Yellow
Write-Host "  2. 确认屏幕右下角已出现「像素小队」悬浮窗（托盘图标右键可随时开关）；" -ForegroundColor Yellow
Write-Host "  3. 开始录屏 -> 回到这里按一下【回车键】，三大真 AI 立刻同时开干！" -ForegroundColor Green
Read-Host "`n>>> 准备好后按【回车键】立即开演"

# Stage 4399 Chrome into PiP (prefer the actual game tab over homepage/search tabs!)
$tabs = (Post-Json "/browser" @{ action="list_tabs"; port=9222 }).tabs
$gameTab = $tabs | Where-Object { $_.title -like "*水果*" -or $_.url -like "*4399.com/flash/*" -or $_.url -like "*game*" } | Select-Object -First 1
if (-not $gameTab) { $gameTab = $tabs | Where-Object { $_.url -like "*4399*" } | Select-Object -First 1 }
if (-not $gameTab) { $gameTab = $tabs[0] }
$tabId = $gameTab.id
Write-Host "  • 已锁定游戏标签页: $($gameTab.title) ($($gameTab.url))" -ForegroundColor Cyan

$chromeWin = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.processName -eq "chrome" -and $_.title -like "*4399*" } | Select-Object -First 1
if (-not $chromeWin) {
    $chromeWin = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.processName -eq "chrome" } | Select-Object -First 1
}
if ($chromeWin) {
    $null = Post-Json "/stage" @{ hwnd = [long]$chromeWin.hwnd }
}

# Clean previous outputs so new files visibly appear on Desktop
foreach ($f in @($docxOut, $xlsxOut, $pdfOut)) {
    if (Test-Path $f) { Remove-Item $f -Force -ErrorAction SilentlyContinue }
}

# Wake up all 3 pixel characters immediately!
$tDs  = (Post-Json "/task" @{ action="start"; taskId="ds_doc";   title="写技术文档.docx"; engine="DeepSeek";    totalSteps=100 }).task.taskId
$tGpt = (Post-Json "/task" @{ action="start"; taskId="gpt_pdf";  title="生成报表 & PDF";  engine="GPT";         totalSteps=100 }).task.taskId
$tAgy = (Post-Json "/task" @{ action="start"; taskId="agy_4399"; title="4399 后台切水果"; engine="Antigravity"; totalSteps=100 }).task.taskId

$null = Post-Json "/task" @{ action="update"; taskId=$tDs;  percent=12; statusText="DeepSeek 正在启动思考..." }
$null = Post-Json "/task" @{ action="update"; taskId=$tGpt; percent=12; statusText="GPT Codex 正在连接 MCP..." }
$null = Post-Json "/task" @{ action="update"; taskId=$tAgy; percent=15; statusText="锁定 4399 画布..." }

Write-Host "`n[开演] 已同时拉起三大真 AI！现在你可以自由移动鼠标，完全不会被抢！" -ForegroundColor Green

$dsLog  = Join-Path $logDir "deepseek_real.log"
$gptLog = Join-Path $logDir "gpt_codex_real.log"

# --- Job 1: Real DeepSeek Harness (node bin.js --profile headless) ---
$dsPrompt = "请立即用 PowerShell 调用本地 GhostStage HTTP API (http://127.0.0.1:18923) 完成后台文档撰写，不要提问确认、不要探测接口，直接按以下确切 JSON 格式发 3 个 UTF-8 POST 请求：1) POST /task 发送 action='update', taskId='ds_doc', percent=50, statusText='DeepSeek 正在撰写 Word...'；2) POST /wps/word 发送 action='create_and_write', filePath='$docxOut', text 由你亲自撰写一段200字左右专业生动的《GhostStage 零抢鼠标后台AI框架技术方案》正文；3) POST /task 发送 action='finish', taskId='ds_doc', ok=true, summary='DeepSeek Word 已生成'。完成后简短汇报即可。"

$jobDeepSeek = Start-Job -ArgumentList $dshJs, $dshCmd, $dsPrompt, $dsLog, $baseUrl, $docxOut, $tDs -ScriptBlock {
    param($dshJs, $dshCmd, $prompt, $logFile, $baseUrl, $docxOut, $tid)
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    $OutputEncoding = [Text.Encoding]::UTF8
    function PJ($p, $o) {
        try { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) | Out-Null } catch {}
    }
    try {
        if ($dshJs) {
            & node $dshJs --profile headless $prompt *>&1 | Tee-Object -FilePath $logFile | Out-Null
        } elseif ($dshCmd) {
            & $dshCmd --profile headless $prompt *>&1 | Tee-Object -FilePath $logFile | Out-Null
        } else {
            & npx -y @deepseek-ai/dsh@0.1.5-rc.1 --profile headless $prompt *>&1 | Tee-Object -FilePath $logFile | Out-Null
        }
    } catch {
        $_ | Out-File -FilePath $logFile -Append -Encoding utf8
    }

    if (Test-Path $docxOut) {
        PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="DeepSeek Word 已生成" }
        return "DeepSeek OK -> $docxOut"
    } else {
        PJ "/task" @{ action="finish"; taskId=$tid; ok=$false; summary="DeepSeek 未生成文件(见日志)" }
        return "DeepSeek 未检测到输出文件，请查看日志: $logFile"
    }
}

# --- Job 2: Real OpenAI Codex CLI (codex exec -m gpt-6.1-sol -> GhostStage HTTP API) ---
$gptPrompt = "请立即用 PowerShell 调用本地 GhostStage HTTP API (http://127.0.0.1:18923) 在后台完成报表与 PDF 导出（严禁使用前景鼠标键盘，全部使用 Invoke-RestMethod 发送 UTF-8 JSON POST）：1) POST /task 发送 action='update', taskId='gpt_pdf', percent=40, statusText='GPT 正在制作季度报表...'；2) POST /wps/excel 发送 action='create_and_write', filePath='$xlsxOut', cell='A1', value='2026 Q4 AI 并行效率报告（GPT-Codex 实测生成）'，再发一次 POST /wps/excel 发送 action='write_cell', filePath='$xlsxOut', cell='A2', value='全程 0 抢鼠标 · 与 DeepSeek & 4399 切水果同步完成'；3) POST /task 发送 action='update', taskId='gpt_pdf', percent=75, statusText='GPT 正在静默导出 PDF...'；4) POST /wps/excel 发送 action='export_pdf', filePath='$xlsxOut', exportPdfPath='$pdfOut'；5) POST /task 发送 action='finish', taskId='gpt_pdf', ok=true, summary='GPT PDF 已导出'。完成后简短回复。"

$jobGpt = Start-Job -ArgumentList $codexCmd, $gptPrompt, $gptLog, $baseUrl, $pdfOut, $tGpt, $scriptDir -ScriptBlock {
    param($codexCmd, $prompt, $logFile, $baseUrl, $pdfOut, $tid, $workDir)
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    $OutputEncoding = [Text.Encoding]::UTF8
    function PJ($p, $o) {
        try { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) | Out-Null } catch {}
    }
    try {
        if ($codexCmd) {
            $prompt | & $codexCmd exec --skip-git-repo-check --dangerously-bypass-approvals-and-sandbox -m gpt-6.1-sol -C $workDir - *>&1 | Tee-Object -FilePath $logFile | Out-Null
        } else {
            "未找到 codex CLI" | Out-File -FilePath $logFile -Encoding utf8
        }
    } catch {
        $_ | Out-File -FilePath $logFile -Append -Encoding utf8
    }

    if (Test-Path $pdfOut) {
        PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="GPT PDF 已导出" }
        return "GPT Codex OK -> $pdfOut"
    } else {
        PJ "/task" @{ action="finish"; taskId=$tid; ok=$false; summary="GPT 未生成PDF(见日志)" }
        return "GPT 未检测到输出 PDF，请查看日志: $logFile"
    }
}

# --- Job 3: Real Antigravity 4399 Fruit Ninja (GhostStage System 1 Reflex) ---
$jobAntigravity = Start-Job -ArgumentList $baseUrl, $tabId, $tAgy -ScriptBlock {
    param($baseUrl, $tabId, $tid)
    function PJ($p, $o) { Invoke-RestMethod "$baseUrl$p" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Compress))) }

    $null = PJ "/reflex/start" @{
        mode = "fruit_ninja"
        source = "cdp"
        cdpPort = 9222
        tabId = $tabId
        intervalMs = 15
        minChroma = 65
        avoidDarkBombs = $true
        bombSafeRadius = 85
        sliceRadius = 95
        maxDurationSeconds = 28
    }

    for ($p = 25; $p -le 95; $p += 10) {
        Start-Sleep -Milliseconds 3200
        $st = Invoke-RestMethod "$baseUrl/reflex/status"
        $null = PJ "/task" @{ action="update"; taskId=$tid; percent=$p; statusText="4399 挥刀 $($st.actionsTriggered) 次" }
    }
    $null = PJ "/reflex/stop" @{}
    $stFinal = Invoke-RestMethod "$baseUrl/reflex/status"
    $null = PJ "/task" @{ action="finish"; taskId=$tid; ok=$true; summary="4399 切完($($stFinal.actionsTriggered)刀)" }
    return "Antigravity 4399 OK -> 挥刀 $($stFinal.actionsTriggered) 次"
}

Write-Host "  • [DeepSeek] 实时日志: $dsLog" -ForegroundColor DarkCyan
Write-Host "  • [GPT]      实时日志: $gptLog" -ForegroundColor DarkGreen
Write-Host "  • [4399]     已进入右下角画中画，正在后台自动切水果..." -ForegroundColor DarkYellow
Write-Host "`n正在等待三大 AI 全部完工（通常需要 20~40 秒，期间可随时按 Ctrl+Alt+Esc 急停）..." -ForegroundColor Gray

Wait-Job $jobDeepSeek, $jobGpt, $jobAntigravity | Out-Null
$results = Receive-Job $jobDeepSeek, $jobGpt, $jobAntigravity -ErrorAction SilentlyContinue
Remove-Job $jobDeepSeek, $jobGpt, $jobAntigravity -Force

Write-Host "`n===================================================================" -ForegroundColor Green
Write-Host "  ✔ 三大真 AI 并行实战结束！" -ForegroundColor Green
foreach ($r in $results) { Write-Host "  • $r" -ForegroundColor White }
Write-Host "===================================================================" -ForegroundColor Green
Write-Host "  提示：按 Ctrl+Alt+R 可召回后台浏览器窗口；详细调用记录在 logs\ 目录。" -ForegroundColor DarkGray
