$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows10.0.19041.0\GhostStage.exe"
$port = 18943
$baseUrl = "http://127.0.0.1:$port"

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# Build a 100% custom-drawn (ZERO UIA button controls!) window simulating a painted game/ERP/WeChat UI
$sync = [hashtable]::Synchronized(@{ Hwnd = 0L; Form = $null; Hits = 0; LastClick = "" })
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
    $f.Text = 'ZeroUiaCustomDrawnApp'
    $f.StartPosition = 'Manual'
    $f.Location = New-Object Drawing.Point(160, 160)
    $f.Size = New-Object Drawing.Size(520, 320)
    $f.BackColor = [Drawing.Color]::FromArgb(24, 28, 36)
    $f.Add_Paint({
        param($s, $e)
        $g = $e.Graphics
        $rect = New-Object Drawing.Rectangle(140, 120, 220, 64)
        $g.FillRectangle([Drawing.Brushes]::ForestGreen, $rect)
        $font = New-Object Drawing.Font('Segoe UI', 18, [Drawing.FontStyle]::Bold)
        $g.DrawString('DEPLOY NOW', $font, [Drawing.Brushes]::White, 166, 136)
    })
    $f.Add_MouseDown({
        param($s, $e)
        $sync.LastClick = "$($e.X),$($e.Y)"
        $rect = New-Object Drawing.Rectangle(140, 120, 220, 64)
        if ($rect.Contains($e.X, $e.Y)) {
            $sync.Hits = $sync.Hits + 1
            $f.Text = "CUSTOM_DRAWN_CLICKED_$($sync.Hits)"
        }
    })
    $f.Add_Shown({ $sync.Hwnd = $f.Handle.ToInt64(); $sync.Form = $f })
    [Windows.Forms.Application]::Run($f)
})
$null = $psApp.BeginInvoke()

$ghostProc = $null
try {
    Write-Host "[1/3] Starting GhostStage v2.1 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 200
        try { $h = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2; if ($h.status -eq "ok") { break } } catch {}
    }
    Write-Host "  OK: version=$($h.version), nativeOcrAvailable=$($h.nativeOcrAvailable)"
    if (-not $h.nativeOcrAvailable) { throw "Windows native OCR not available!" }

    for ($i = 0; $i -lt 30; $i++) { if ($sync.Hwnd -ne 0) { break }; Start-Sleep -Milliseconds 100 }
    $hwnd = [long]$sync.Hwnd
    $null = Invoke-RestMethod "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwnd } | ConvertTo-Json)
    Start-Sleep -Milliseconds 250

    Write-Host "[2/3] Clicking ZERO-UIA custom-drawn 'DEPLOY NOW' button via fast_act (1st time: auto offline OCR)..."
    $r1 = Invoke-RestMethod "$baseUrl/fast-act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $hwnd; intent = "DEPLOY"; action = "click"
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 150
    Write-Host "  OK: 1st hit -> ok=$($r1.ok), channel=$($r1.channel), matched='$($r1.matched)', pos=($($r1.x),$($r1.y)), elapsed=$($r1.elapsedMs)ms, hits=$($sync.Hits), lastClick='$($sync.LastClick)'"
    if (-not $r1.ok -or $sync.Hits -lt 1) { throw "Failed to click custom-drawn button via offline OCR!" }

    Write-Host "[3/3] Clicking same custom-drawn button 2nd time (pure AppMap cache, ZERO OCR / ZERO screenshot)..."
    $r2 = Invoke-RestMethod "$baseUrl/fast-act" -Method Post -ContentType "application/json" -Body (@{
        hwnd = $hwnd; intent = "DEPLOY"; action = "click"
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 150
    Write-Host "  OK: 2nd hit -> ok=$($r2.ok), fromCache=$($r2.fromCache), elapsed=$($r2.elapsedMs)ms, hits=$($sync.Hits)"
    if (-not $r2.fromCache -or $sync.Hits -lt 2) { throw "2nd cached hit failed!" }

    Write-Host "`nZERO-UIA CUSTOM-DRAWN APP BREAKTHROUGH PASSED!" -ForegroundColor Green
}
finally {
    if ($sync.Form) { try { $sync.Form.BeginInvoke([Action]{ $sync.Form.Close() }) | Out-Null } catch {} }
    try { $psApp.Dispose(); $rs.Close(); $rs.Dispose() } catch {}
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
}
