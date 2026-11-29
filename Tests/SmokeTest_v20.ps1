$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows\GhostStage.exe"
$port = 18941
$baseUrl = "http://127.0.0.1:$port"

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$sync = [hashtable]::Synchronized(@{ Hwnd = 0L; Form = $null })
$rs = [runspacefactory]::CreateRunspace()
$rs.ApartmentState = "STA"
$rs.ThreadOptions = "ReuseThread"
$rs.Open()
$rs.SessionStateProxy.SetVariable("sync", $sync)
$psApp = [powershell]::Create()
$psApp.Runspace = $rs
[void]$psApp.AddScript({
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $f = New-Object Windows.Forms.Form
    $f.Text = 'UnknownThirdPartyApp'
    $f.StartPosition = 'Manual'
    $f.Location = New-Object Drawing.Point(160, 160)
    $f.Size = New-Object Drawing.Size(480, 300)
    $lbl = New-Object Windows.Forms.Label
    $lbl.Text = 'IDLE'
    $lbl.Location = New-Object Drawing.Point(20, 20)
    $lbl.AutoSize = $true
    $tb = New-Object Windows.Forms.TextBox
    $tb.Name = 'InputBox'; $tb.AccessibleName = 'InputBox'
    $tb.Location = New-Object Drawing.Point(20, 70); $tb.Size = New-Object Drawing.Size(300, 30)
    $btn = New-Object Windows.Forms.Button
    $btn.Text = 'SubmitAction'
    $btn.Location = New-Object Drawing.Point(20, 120); $btn.Size = New-Object Drawing.Size(140, 36)
    $btn.Add_Click({ $lbl.Text = 'SUBMITTED: ' + $tb.Text })
    $f.Controls.AddRange(@($lbl, $tb, $btn))
    $f.Add_Shown({ $sync.Hwnd = $f.Handle.ToInt64(); $sync.Form = $f })
    [Windows.Forms.Application]::Run($f)
})
$null = $psApp.BeginInvoke()

$ghostProc = $null
try {
    Write-Host "[1/5] Starting GhostStage v2.0 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 200
        try { $h = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2; if ($h.status -eq "ok") { break } } catch {}
    }
    if ($h.version -ne "2.0.0") { throw "Expected version 2.0.0, got $($h.version)" }
    Write-Host "  OK: version=$($h.version)"

    for ($i = 0; $i -lt 30; $i++) { if ($sync.Hwnd -ne 0) { break }; Start-Sleep -Milliseconds 100 }
    $hwnd = [long]$sync.Hwnd
    $null = Invoke-RestMethod "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwnd } | ConvertTo-Json)

    Write-Host "[2/5] Testing AppMap ZERO-SCREENSHOT learning & fast_act speed..."
    $learn = Invoke-RestMethod "$baseUrl/appmap/learn" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwnd; force = $true } | ConvertTo-Json)
    Write-Host "  OK: First learn (0 screenshots) -> $($learn.processName) indexed $($learn.controlCount) controls in $($learn.elapsedMs) ms"

    $a1 = Invoke-RestMethod "$baseUrl/fast-act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $hwnd; intent = "InputBox"; action = "set_text"; text = "ZERO_SCREENSHOT_V2"
    } | ConvertTo-Json)
    $a2 = Invoke-RestMethod "$baseUrl/fast-act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $hwnd; intent = "SubmitAction"; action = "click"
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 100
    $uia = Invoke-RestMethod "$baseUrl/uia?hwnd=$hwnd"
    $doneLbl = $uia.nodes | Where-Object { $_.name -eq "SUBMITTED: ZERO_SCREENSHOT_V2" } | Select-Object -First 1
    if (-not $doneLbl) { throw "fast_act did not update target label!" }
    Write-Host "  OK: fast_act set_text ($($a1.elapsedMs)ms, cache=$($a1.fromCache)) + click ($($a2.elapsedMs)ms, cache=$($a2.fromCache), channel=$($a2.channel)) -> '$($doneLbl.name)'"

    Write-Host "[3/5] Testing real-time TaskProgressTracker (/task)..."
    $t1 = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json" -Body '{"action":"start","title":"Proteus自动调参","totalSteps":4,"engine":"Codex"}'
    $tid = $t1.task.taskId
    $t2 = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json" -Body (@{ action="update"; taskId=$tid; currentStep=2; statusText="正在编译HEX" } | ConvertTo-Json)
    $t3 = Invoke-RestMethod "$baseUrl/task" -Method Post -ContentType "application/json" -Body (@{ action="finish"; taskId=$tid; ok=$true; summary="全部通过" } | ConvertTo-Json)
    if ($t2.task.percent -ne 50 -or $t3.task.percent -ne 100) { throw "Task progress mismatch!" }
    Write-Host "  OK: Task [$tid] progressed 0% -> $($t2.task.percent)% -> $($t3.task.percent)%"

    Write-Host "[4/5] Testing AiClientScanner (/ai-clients)..."
    $clients = (Invoke-RestMethod "$baseUrl/ai-clients").clients
    $summary = ($clients | Where-Object { $_.installed } | ForEach-Object { "$($_.id):connected=$($_.connected)" }) -join ", "
    Write-Host "  OK: Detected installed AI clients -> $summary"

    Write-Host "[5/5] Verifying MCP v2.0 exposes 19 tools..."
    $mcp = Invoke-RestMethod "$baseUrl/mcp" -Method Post -ContentType "application/json" -Body '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
    if ($mcp.result.tools.Count -lt 19) { throw "Expected 19 MCP tools, got $($mcp.result.tools.Count)" }
    Write-Host "  OK: MCP exposes $($mcp.result.tools.Count) tools!"

    Write-Host "`nALL v2.0 TESTS PASSED!" -ForegroundColor Green
}
finally {
    if ($sync.Form) { try { $sync.Form.BeginInvoke([Action]{ $sync.Form.Close() }) | Out-Null } catch {} }
    try { $psApp.Dispose(); $rs.Close(); $rs.Dispose() } catch {}
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
}
