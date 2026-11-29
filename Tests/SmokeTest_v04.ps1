$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows\GhostStage.exe"
$port = 18931
$baseUrl = "http://127.0.0.1:$port"
$cdpPort = 9233
$tempXlsx = Join-Path $env:TEMP "ghoststage_wps_test.xlsx"

if (Test-Path $tempXlsx) { Remove-Item $tempXlsx -Force }

function Start-CanvasTestForm() {
    $script = @"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
`$f = New-Object Windows.Forms.Form
`$f.Text = 'GhostStageCanvasTarget'
`$f.StartPosition = 'Manual'
`$f.Location = New-Object Drawing.Point(180, 180)
`$f.Size = New-Object Drawing.Size(480, 320)
`$f.BackColor = [Drawing.Color]::FromArgb(30, 34, 44)
`$script:moves = 0
`$script:down = `$false
`$lbl = New-Object Windows.Forms.Label
`$lbl.Text = 'DRAG_IDLE'
`$lbl.ForeColor = [Drawing.Color]::White
`$lbl.Font = New-Object Drawing.Font('Segoe UI', 14, [Drawing.FontStyle]::Bold)
`$lbl.AutoSize = `$true
`$lbl.Location = New-Object Drawing.Point(20, 20)
`$f.Controls.Add(`$lbl)
`$f.Add_MouseDown({ `$script:down = `$true; `$script:moves = 0 })
`$f.Add_MouseMove({ if (`$script:down) { `$script:moves++ } })
`$f.Add_MouseUp({ if (`$script:down) { `$script:down = `$false; `$lbl.Text = "DRAG_DONE:`$(`$script:moves)" } })
[Windows.Forms.Application]::Run(`$f)
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    return Start-Process -FilePath "powershell.exe" -ArgumentList "-NoProfile -WindowStyle Hidden -EncodedCommand $encoded" -PassThru
}

$ghostProc = $null
$canvasProc = $null
$cdpChromeBefore = @(Get-Process chrome -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)

try {
    Write-Host "[1/6] Starting GhostStage v0.4 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 250
        try {
            $h = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2
            if ($h.status -eq "ok") { break }
        } catch {}
    }
    Write-Host "  OK: version=$($h.version), userIdleMs=$($h.userIdleMs)"

    Write-Host "[2/6] Testing background interpolated DRAG on off-screen canvas..."
    $canvasProc = Start-CanvasTestForm
    $hwndLong = 0L
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 200
        $wins = (Invoke-RestMethod "$baseUrl/windows").windows
        $m = $wins | Where-Object { $_.title -eq "GhostStageCanvasTarget" } | Select-Object -First 1
        if ($m) { $hwndLong = [long]$m.hwnd; break }
    }
    if ($hwndLong -eq 0) { throw "Canvas target window not found." }
    $null = Invoke-RestMethod "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwndLong } | ConvertTo-Json)
    $dragRes = Invoke-RestMethod "$baseUrl/computer-use" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $hwndLong; action = "drag"; x = 80; y = 140; endX = 360; endY = 220; steps = 10; durationMs = 120
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 150
    $uia = Invoke-RestMethod "$baseUrl/uia?hwnd=$hwndLong"
    $dragLbl = $uia.nodes | Where-Object { $_.name -like "DRAG_DONE:*" } | Select-Object -First 1
    if (-not $dragLbl) { throw "Background drag did not complete on canvas!" }
    Write-Host "  OK: Off-screen canvas drag verified -> $($dragLbl.name) ($($dragRes.channel))"
    $null = Invoke-RestMethod "$baseUrl/recall" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwndLong; activate = $false } | ConvertTo-Json)

    Write-Host "[3/6] Testing Chrome native CDP (headless zero-hijack web automation)..."
    $testHtmlUrl = 'data:text/html,<input id="q" style="font-size:20px" autofocus>'
    $launch = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "launch"; browser = "chrome"; port = $cdpPort; headless = $true; url = $testHtmlUrl
    } | ConvertTo-Json)
    if (-not $launch.ok) { throw "CDP launch failed: $($launch.message)" }
    Start-Sleep -Milliseconds 500
    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{ action = "click"; port = $cdpPort; x = 60; y = 25 } | ConvertTo-Json)
    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{ action = "type"; port = $cdpPort; text = "CDP_OK_中文" } | ConvertTo-Json)))
    $evalRes = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{ action = "eval"; port = $cdpPort; js = "document.getElementById('q').value" } | ConvertTo-Json)
    $shotRes = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{ action = "screenshot"; port = $cdpPort } | ConvertTo-Json)
    if ($evalRes.value -ne "CDP_OK_中文" -or [string]::IsNullOrWhiteSpace($shotRes.screenshotBase64)) {
        throw "CDP type/eval/screenshot verification failed! got=$($evalRes.value)"
    }
    Write-Host "  OK: Chrome CDP click + Chinese insertText + eval ('$($evalRes.value)') + screenshot ($($shotRes.screenshotBase64.Length) b64 chars) verified!"

    Write-Host "[4/6] Testing WPS Spreadsheets COM + FileTimeMachine auto-backup & restore..."
    $w1 = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "create_and_write"; filePath = $tempXlsx; cell = "A1"; value = "WPS_ORIGINAL_VALUE"
    } | ConvertTo-Json)))
    if (-not $w1.ok) { throw "WPS create_and_write failed: $($w1.message)" }

    $w2 = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        action = "write_cell"; filePath = $tempXlsx; cell = "A1"; value = "AI_MISTAKE_VALUE"
    } | ConvertTo-Json)))
    if (-not $w2.ok -or -not $w2.backupId) { throw "WPS overwrite or backup failed!" }

    $rest = Invoke-RestMethod "$baseUrl/backups/restore" -Method Post -ContentType "application/json" -Body (@{ backupId = $w2.backupId } | ConvertTo-Json)
    if (-not $rest.ok) { throw "TimeMachine restore failed!" }

    $r1 = Invoke-RestMethod "$baseUrl/wps/excel" -Method Post -ContentType "application/json" -Body (@{
        action = "read_cell"; filePath = $tempXlsx; cell = "A1"
    } | ConvertTo-Json)
    if ($r1.value -ne "WPS_ORIGINAL_VALUE") { throw "Expected restored value 'WPS_ORIGINAL_VALUE', got '$($r1.value)'" }
    Write-Host "  OK: WPS COM write + auto-backup ($($w2.backupId)) + 1-click TimeMachine restore verified -> '$($r1.value)'"

    Write-Host "[5/6] Testing SolidWorks 2025 COM readiness..."
    $sw = Invoke-RestMethod "$baseUrl/solidworks" -Method Post -ContentType "application/json" -Body (@{ action = "status" } | ConvertTo-Json)
    Write-Host "  OK: SolidWorks -> installed=$($sw.installed), running=$($sw.running)"

    Write-Host "[6/6] Testing MCP v0.4 tool count (expected 13 tools)..."
    $mcpList = Invoke-RestMethod "$baseUrl/mcp" -Method Post -ContentType "application/json" -Body (@{ jsonrpc = "2.0"; id = 1; method = "tools/list" } | ConvertTo-Json)
    if ($mcpList.result.tools.Count -lt 13) { throw "Expected 13 MCP tools, got $($mcpList.result.tools.Count)" }
    Write-Host "  OK: MCP exposes $($mcpList.result.tools.Count) tools: $(($mcpList.result.tools | ForEach-Object { $_.name }) -join ', ')"

    Write-Host "`nALL v0.4 REAL-APP TESTS PASSED!" -ForegroundColor Green
}
finally {
    if ($canvasProc -and -not $canvasProc.HasExited) { try { $canvasProc.Kill() } catch {} }
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
    if (Test-Path $tempXlsx) { try { Remove-Item $tempXlsx -Force } catch {} }
    # Clean up only the headless test chrome we launched
    Get-Process chrome -ErrorAction SilentlyContinue | Where-Object { $cdpChromeBefore -notcontains $_.Id } | ForEach-Object {
        try { $_.Kill() } catch {}
    }
}
