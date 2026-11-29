$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows\GhostStage.exe"
$port = 18929
$baseUrl = "http://127.0.0.1:$port"
$captureOut = Join-Path $PSScriptRoot "captured_staged_v02.png"
$recoveryFile = Join-Path $env:LOCALAPPDATA "GhostStage\staged_recovery.json"

if (-not (Test-Path $exePath)) {
    throw "GhostStage.exe not found at $exePath"
}

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class TestWin32 {
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
}
"@

function Start-InteractiveTestForm() {
    $script = @"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
`$f = New-Object Windows.Forms.Form
`$f.Text = 'GhostStageTestTarget'
`$f.StartPosition = 'Manual'
`$f.Location = New-Object Drawing.Point(160, 160)
`$f.BackColor = [Drawing.Color]::SteelBlue
`$f.Size = New-Object Drawing.Size(540, 340)

`$lbl = New-Object Windows.Forms.Label
`$lbl.Name = 'StatusLabel'
`$lbl.Text = 'READY'
`$lbl.ForeColor = [Drawing.Color]::White
`$lbl.Font = New-Object Drawing.Font('Segoe UI', 14, [Drawing.FontStyle]::Bold)
`$lbl.AutoSize = `$true
`$lbl.Location = New-Object Drawing.Point(36, 40)

`$tb = New-Object Windows.Forms.TextBox
`$tb.Name = 'InputBox'
`$tb.AccessibleName = 'InputBox'
`$tb.Size = New-Object Drawing.Size(340, 32)
`$tb.Font = New-Object Drawing.Font('Segoe UI', 12)
`$tb.Location = New-Object Drawing.Point(36, 100)

`$btn = New-Object Windows.Forms.Button
`$btn.Name = 'SubmitBtn'
`$btn.Text = 'SubmitAction'
`$btn.Size = New-Object Drawing.Size(160, 40)
`$btn.BackColor = [Drawing.Color]::White
`$btn.Location = New-Object Drawing.Point(36, 160)
`$btn.Add_Click({
    `$lbl.Text = 'SUBMITTED: ' + `$tb.Text
})

`$f.Controls.Add(`$lbl)
`$f.Controls.Add(`$tb)
`$f.Controls.Add(`$btn)
[Windows.Forms.Application]::Run(`$f)
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    return Start-Process -FilePath "powershell.exe" -ArgumentList "-NoProfile -WindowStyle Hidden -EncodedCommand $encoded" -PassThru
}

function Wait-WindowHwnd([string]$Title) {
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 200
        $wins = Invoke-RestMethod -Uri "$baseUrl/windows" -Method Get
        $match = $wins.windows | Where-Object { $_.title -eq $Title } | Select-Object -First 1
        if ($match) { return [long]$match.hwnd }
    }
    throw "Failed to discover window '$Title' via /windows."
}

$ghostProc = $null
$targetProc = $null

try {
    Write-Host "[1/7] Starting GhostStage v0.2 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru

    $healthy = $false
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 250
        try {
            $h = Invoke-RestMethod -Uri "$baseUrl/health" -Method Get -TimeoutSec 2
            if ($h.status -eq "ok") { $healthy = $true; break }
        } catch {}
    }
    if (-not $healthy) { throw "GhostStage /health did not respond." }
    Write-Host "  OK: /health -> version=$($h.version), firewallEnabled=$($h.firewallEnabled)"

    Write-Host "[2/7] Launching interactive test target window..."
    $targetProc = Start-InteractiveTestForm
    $targetLong = Wait-WindowHwnd "GhostStageTestTarget"
    $targetHwnd = [IntPtr]::new($targetLong)
    Write-Host "  OK: Discovered GhostStageTestTarget -> HWND = $targetLong"

    Write-Host "[3/7] Staging target window off-screen & verifying recovery file..."
    $stageRes = Invoke-RestMethod -Uri "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = $targetLong } | ConvertTo-Json)
    if (-not $stageRes.ok) { throw "Stage failed: $($stageRes.message)" }
    if ([TestWin32]::IsIconic($targetHwnd)) { throw "Window should not be minimized!" }
    if (-not (Test-Path $recoveryFile)) { throw "Recovery file not persisted at $recoveryFile" }
    Write-Host "  OK: Staged at ($($stageRes.stagedX), $($stageRes.stagedY)), recovery file created."

    Write-Host "[4/7] Inspecting off-screen window UIA tree silently (/uia)..."
    $uia1 = Invoke-RestMethod -Uri "$baseUrl/uia?hwnd=$targetLong" -Method Get
    $btnNode = $uia1.nodes | Where-Object { $_.name -eq "SubmitAction" } | Select-Object -First 1
    if (-not $btnNode) { throw "SubmitAction button not found in UIA tree!" }
    Write-Host "  OK: Found $($uia1.count) UIA nodes including button '$($btnNode.name)' (patterns: $($btnNode.patterns -join ','))"

    Write-Host "[5/7] Setting text & clicking button SILENTLY off-screen (/act)..."
    $setRes = Invoke-RestMethod -Uri "$baseUrl/act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong
        action = "set_text"
        nameContains = "InputBox"
        text = "HelloFromGhostStage"
    } | ConvertTo-Json)
    if (-not $setRes.ok) { throw "set_text failed: $($setRes.message)" }

    $clickRes = Invoke-RestMethod -Uri "$baseUrl/act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong
        action = "click"
        nameContains = "SubmitAction"
    } | ConvertTo-Json)
    if (-not $clickRes.ok) { throw "click failed: $($clickRes.message)" }

    Start-Sleep -Milliseconds 150
    $uia2 = Invoke-RestMethod -Uri "$baseUrl/uia?hwnd=$targetLong" -Method Get
    $updatedLbl = $uia2.nodes | Where-Object { $_.name -eq "SUBMITTED: HelloFromGhostStage" } | Select-Object -First 1
    if (-not $updatedLbl) { throw "Label did not update to 'SUBMITTED: HelloFromGhostStage'!" }
    Write-Host "  OK: Silent background set_text ($($setRes.channel)) + click ($($clickRes.channel)) verified -> '$($updatedLbl.name)'"

    Write-Host "[6/8] Testing /computer-use coordinate click + Unicode type + scroll off-screen..."
    # Find SubmitBtn and InputBox coordinates relative to window top-left from UIA
    $winNode = $uia2.nodes | Select-Object -First 1
    $tbNode = $uia2.nodes | Where-Object { $_.name -eq "InputBox" -or $_.controlType -eq "Edit" } | Select-Object -First 1
    $btnNode2 = $uia2.nodes | Where-Object { $_.name -eq "SubmitAction" } | Select-Object -First 1
    $tbRelX = [int](($tbNode.x - $winNode.x) + ($tbNode.width / 2))
    $tbRelY = [int](($tbNode.y - $winNode.y) + ($tbNode.height / 2))
    $btnRelX = [int](($btnNode2.x - $winNode.x) + ($btnNode2.width / 2))
    $btnRelY = [int](($btnNode2.y - $winNode.y) + ($btnNode2.height / 2))

    # First clear via set_text, then use computer_use coordinate click + type (with Chinese) + coordinate click Submit
    $null = Invoke-RestMethod -Uri "$baseUrl/act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong; action = "set_text"; nameContains = "InputBox"; text = ""
    } | ConvertTo-Json)

    $cuClickTb = Invoke-RestMethod -Uri "$baseUrl/computer-use" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong; action = "click"; x = $tbRelX; y = $tbRelY
    } | ConvertTo-Json)
    if (-not $cuClickTb.ok) { throw "computer-use click textbox failed: $($cuClickTb.message)" }

    $cuType = Invoke-RestMethod -Uri "$baseUrl/computer-use" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        hwnd = $targetLong; action = "type"; x = $tbRelX; y = $tbRelY; text = "GPT后台零抢鼠标"
    } | ConvertTo-Json)))
    if (-not $cuType.ok) { throw "computer-use type failed: $($cuType.message)" }

    $cuClickBtn = Invoke-RestMethod -Uri "$baseUrl/computer-use" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong; action = "click"; x = $btnRelX; y = $btnRelY; returnScreenshot = $true
    } | ConvertTo-Json)
    if (-not $cuClickBtn.ok -or [string]::IsNullOrWhiteSpace($cuClickBtn.screenshotBase64)) {
        throw "computer-use click button or returnScreenshot failed!"
    }

    Start-Sleep -Milliseconds 150
    $uia3 = Invoke-RestMethod -Uri "$baseUrl/uia?hwnd=$targetLong" -Method Get
    $updatedLbl2 = $uia3.nodes | Where-Object { $_.name -eq "SUBMITTED: GPT后台零抢鼠标" } | Select-Object -First 1
    if (-not $updatedLbl2) { throw "Computer-Use coordinate workflow did not update label to 'SUBMITTED: GPT后台零抢鼠标'!" }
    Write-Host "  OK: /computer-use coordinate click ($($cuClickBtn.channel)) + Chinese type ($($cuType.channel)) + screenshot verified!"

    Write-Host "[7/8] Testing --mcp-stdio bridge (for Antigravity / deepseek-harness / Cursor)..."
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.Arguments = "--mcp-stdio --port $port"
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $bridge = [System.Diagnostics.Process]::Start($psi)
    $bridge.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}')
    $bridge.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $bridge.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
    $bridge.StandardInput.Close()
    $line1 = $bridge.StandardOutput.ReadLine()
    $line2 = $bridge.StandardOutput.ReadLine()
    $bridge.WaitForExit(3000) | Out-Null
    $mcpStdioTools = ($line2 | ConvertFrom-Json).result.tools
    if ($mcpStdioTools.Count -lt 8) { throw "Expected 8 tools via --mcp-stdio, got $($mcpStdioTools.Count)" }
    Write-Host "  OK: --mcp-stdio returned $($mcpStdioTools.Count) tools: $(($mcpStdioTools | ForEach-Object { $_.name }) -join ', ')"

    Write-Host "[8/8] Capturing final PNG & recalling cleanly..."
    Invoke-WebRequest -Uri "$baseUrl/capture?hwnd=$targetLong" -OutFile $captureOut
    $fileInfo = Get-Item $captureOut
    Write-Host "  OK: Captured final PNG $($fileInfo.Length) bytes"

    $recallRes = Invoke-RestMethod -Uri "$baseUrl/recall" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $targetLong; activate = $false
    } | ConvertTo-Json)
    if (-not $recallRes.ok) { throw "Recall failed: $($recallRes.message)" }
    if (Test-Path $recoveryFile) { throw "Recovery file should be cleaned up when no staged windows remain." }
    Write-Host "  OK: Recalled cleanly & recovery file removed."

    Write-Host "`nALL v0.3 END-TO-END TESTS PASSED!" -ForegroundColor Green
}
finally {
    foreach ($p in @($targetProc, $ghostProc)) {
        if ($p -and -not $p.HasExited) {
            try { $p.Kill() } catch {}
        }
    }
}
