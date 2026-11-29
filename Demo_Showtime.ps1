$ErrorActionPreference = "Stop"

$baseUrl = "http://127.0.0.1:18923"
$exePath = "E:\gemine output\GhostStage\dist\GhostStage.exe"
$cdpPort = 9222
$desktop = [Environment]::GetFolderPath("Desktop")
$xlsxOut = Join-Path $desktop "GhostStage_演示报表.xlsx"
$pdfOut  = Join-Path $desktop "GhostStage_演示报表.pdf"

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "  GhostStage v2.1 一键录屏演示导演脚本 (真实办公场景)" -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan

# 1. Ensure GhostStage daemon is running
$ok = $false
try { if ((Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2).status -eq "ok") { $ok = $true } } catch {}
if (-not $ok) {
    Write-Host "[准备] 正在启动 GhostStage.exe ..."
    Start-Process $exePath
    Start-Sleep -Seconds 2
}

Write-Host "`n请现在开启录屏软件！3 秒后自动开演..." -ForegroundColor Yellow
Write-Host "提示：演示期间请你在主屏随便晃鼠标、在记事本里打字，证明鼠标 100% 不被抢！" -ForegroundColor Green
3..1 | ForEach-Object { Write-Host "  $_ ..." -ForegroundColor Yellow; Start-Sleep -Seconds 1 }

# Start live progress bar in PiP overlay
$t = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
    action = "start"; title = "AI 后台办公三连击"; totalSteps = 100; engine = "GhostStage"
} | ConvertTo-Json)))
$tid = $t.task.taskId

try {
    # Step 1: Launch real visible Chrome CDP page & stage it to PiP immediately
    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "update"; taskId = $tid; percent = 15; statusText = "启动后台浏览器并送入画中画..."
    } | ConvertTo-Json)))

    $demoHtml = Join-Path $env:TEMP "ghoststage_office_demo.html"
    @'
<!DOCTYPE html><html><head><meta charset="utf-8"><title>GhostStage 后台网页办公演示</title>
<style>
  body { font-family:"Microsoft YaHei UI",sans-serif; background:#0f172a; color:#f8fafc; padding:36px; }
  .card { background:#1e293b; border-radius:12px; padding:28px; max-width:680px; margin:auto; box-shadow:0 10px 30px rgba(0,0,0,.4); }
  h2 { margin-top:0; color:#38bdf8; }
  input { width:72%; padding:12px 14px; font-size:18px; border-radius:8px; border:1px solid #334155; background:#0f172a; color:#fff; }
  button { padding:12px 22px; font-size:18px; border-radius:8px; border:none; background:#22c55e; color:#fff; font-weight:bold; margin-left:8px; }
  #log { margin-top:20px; font-size:16px; line-height:1.8; color:#cbd5e1; }
  .ok { color:#4ade80; font-weight:bold; }
</style></head>
<body><div class="card">
  <h2>GhostStage 后台无感网页自动化</h2>
  <div>
    <input id="q" placeholder="等待 AI 后台输入..." />
    <button id="go" onclick="runSearch()">提交检索</button>
  </div>
  <div id="log">状态：等待指令中...</div>
</div>
<script>
function runSearch() {
  const v = document.getElementById('q').value;
  document.getElementById('log').innerHTML =
    '<div class="ok">✔ 已后台零抢鼠标收到检索词：' + v + '</div>' +
    '<div>• 抓取到 2026 Q4 关键业务指标：营收 ¥1,280,000（+34.2%）</div>' +
    '<div>• 正在同步写入桌面 WPS Excel 报表并导出 PDF...</div>';
}
</script></body></html>
'@ | Set-Content -Path $demoHtml -Encoding UTF8
    $demoUrl = "file:///" + ($demoHtml -replace '\\', '/')

    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "launch"; browser = "chrome"; port = $cdpPort; headless = $false; url = $demoUrl
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 1200
    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "navigate"; port = $cdpPort; url = $demoUrl
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 600

    # Stage Chrome into GhostStage background stage so it streams live in PiP!
    $chromeWin = (Invoke-RestMethod "$baseUrl/windows").windows | Where-Object { $_.title -like "*GhostStage 后台网页办公演示*" } | Select-Object -First 1
    if ($chromeWin) {
        $null = Invoke-RestMethod "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = [long]$chromeWin.hwnd } | ConvertTo-Json)
    }

    # Step 2: Zero-hijack CDP typing & clicking inside the staged browser
    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "update"; taskId = $tid; percent = 40; statusText = "后台静默填写网页并抓取数据..."
    } | ConvertTo-Json)))
    Start-Sleep -Milliseconds 700

    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "eval"; port = $cdpPort; js = "document.getElementById('q').focus()"
    } | ConvertTo-Json)
    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "type"; port = $cdpPort; text = "2026 Q4 季度销售汇总分析"
    } | ConvertTo-Json)))
    Start-Sleep -Milliseconds 900

    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "eval"; port = $cdpPort; js = "document.getElementById('go').click()"
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 1200

    # Step 3: Silent WPS Excel COM report creation + PDF export (0 popups, 0 mouse hijack)
    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "update"; taskId = $tid; percent = 70; statusText = "后台 WPS COM 生成 Excel 报表..."
    } | ConvertTo-Json)))

    if (Test-Path $xlsxOut) { Remove-Item $xlsxOut -Force }
    if (Test-Path $pdfOut)  { Remove-Item $pdfOut  -Force }

    $null = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "create_and_write"; filePath = $xlsxOut; cell = "A1"; value = "2026 Q4 业务汇总（GhostStage 后台零抢鼠标自动生成）"
    } | ConvertTo-Json)))
    $null = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "write_cell"; filePath = $xlsxOut; cell = "A2"; value = "总营收：¥1,280,000  |  同比增长：+34.2%  |  全程 0 抢鼠标"
    } | ConvertTo-Json)))

    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "update"; taskId = $tid; percent = 90; statusText = "后台静默导出 PDF 并生成时光机备份..."
    } | ConvertTo-Json)))

    $null = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "export_pdf"; filePath = $xlsxOut; exportPdfPath = $pdfOut
    } | ConvertTo-Json)))

    # Finish 100%!
    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "finish"; taskId = $tid; ok = $true; summary = "全部完成！桌面已生成 Excel + PDF（0 抢鼠标）"
    } | ConvertTo-Json)))

    Write-Host "`n✔ 演示完成！快看桌面已经静悄悄生成了：" -ForegroundColor Green
    Write-Host "  1. $xlsxOut"
    Write-Host "  2. $pdfOut"
    Write-Host "  （按 Ctrl+Alt+R 可把后台浏览器一键召回主屏）`n" -ForegroundColor Cyan
}
catch {
    $null = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "finish"; taskId = $tid; ok = $false; summary = $_.Exception.Message
    } | ConvertTo-Json)))
    throw
}
