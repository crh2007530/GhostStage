$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "dist\GhostStage.exe"
$port = 18933
$baseUrl = "http://127.0.0.1:$port"
$cdpPort = 9235
$cdpChromeBefore = @(Get-Process chrome -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 200
    try { if ((Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2).status -eq "ok") { break } } catch {}
}

# 1. Check Keil UV4 installation
$keilPaths = @(
    "C:\Keil_v5\UV4\UV4.exe",
    "D:\Keil_v5\UV4\UV4.exe",
    "E:\Keil_v5\UV4\UV4.exe",
    "C:\Program Files\Keil_v5\UV4\UV4.exe"
)
$keilExe = $keilPaths | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $keilExe) {
    $regKeil = (Get-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\Keil\Products\MDK" -ErrorAction SilentlyContinue).Path
    if ($regKeil -and (Test-Path (Join-Path $regKeil "UV4\UV4.exe"))) { $keilExe = Join-Path $regKeil "UV4\UV4.exe" }
}
Write-Host "=== [0] Environment Check ==="
Write-Host "Keil UV4: $(if ($keilExe) { $keilExe } else { 'Not in default paths (can still stage any running UV4 window)' })"

# 2. Launch a multiline code editor window in an STA background thread for instant HWND
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$sync = [hashtable]::Synchronized(@{ Hwnd = 0L; Form = $null })
$rs = [runspacefactory]::CreateRunspace()
$rs.ApartmentState = "STA"
$rs.ThreadOptions = "ReuseThread"
$rs.Open()
$rs.SessionStateProxy.SetVariable("sync", $sync)
$psEditor = [powershell]::Create()
$psEditor.Runspace = $rs
[void]$psEditor.AddScript({
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $f = New-Object Windows.Forms.Form
    $f.Text = 'GhostStageKeilBench'
    $f.StartPosition = 'Manual'
    $f.Location = New-Object Drawing.Point(160, 160)
    $f.Size = New-Object Drawing.Size(640, 420)
    $tb = New-Object Windows.Forms.TextBox
    $tb.Name = 'CodeEditor'
    $tb.AccessibleName = 'CodeEditor'
    $tb.Multiline = $true
    $tb.Location = New-Object Drawing.Point(10, 10)
    $tb.Size = New-Object Drawing.Size(600, 360)
    $f.Controls.Add($tb)
    $f.Add_Shown({ $sync.Hwnd = $f.Handle.ToInt64(); $sync.Form = $f })
    [Windows.Forms.Application]::Run($f)
})
$editorHandle = $psEditor.BeginInvoke()

$cCode = @"
#include "stm32f10x.h"
void GPIO_LED_Init(void) {
    GPIO_InitTypeDef GPIO_InitStructure;
    RCC_APB2PeriphClockCmd(RCC_APB2Periph_GPIOC, ENABLE);
    GPIO_InitStructure.GPIO_Pin = GPIO_Pin_13;
    GPIO_InitStructure.GPIO_Mode = GPIO_Mode_Out_PP;
    GPIO_InitStructure.GPIO_Speed = GPIO_Speed_50MHz;
    GPIO_Init(GPIOC, &GPIO_InitStructure);
}
int main(void) {
    GPIO_LED_Init();
    while (1) {
        GPIO_ResetBits(GPIOC, GPIO_Pin_13);
        for (volatile int i = 0; i < 500000; i++);
        GPIO_SetBits(GPIOC, GPIO_Pin_13);
    }
}
"@

try {
    for ($i = 0; $i -lt 40; $i++) {
        if ($sync.Hwnd -ne 0) { break }
        Start-Sleep -Milliseconds 100
    }
    $hwnd = [long]$sync.Hwnd
    if ($hwnd -eq 0) { throw "GhostStageKeilBench window failed to initialize." }
    $null = Invoke-RestMethod "$baseUrl/stage" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwnd } | ConvertTo-Json)

    Write-Host "`n=== [1] Keil-Style Background Coding Speed Benchmark ($($cCode.Length) chars STM32 C code) ==="

    # Mode A: Direct .c file write (Keil auto-reloads modified source files instantly, 0 mouse hijack)
    $tmpC = Join-Path $env:TEMP "ghoststage_keil_bench.c"
    $swA = [Diagnostics.Stopwatch]::StartNew()
    [IO.File]::WriteAllText($tmpC, $cCode, [Text.Encoding]::UTF8)
    $swA.Stop()
    $cpsA = [Math]::Round($cCode.Length / [Math]::Max(0.0001, $swA.Elapsed.TotalSeconds), 0)
    Write-Host "  Mode A (Direct .c file write for Keil auto-reload): $([Math]::Round($swA.Elapsed.TotalMilliseconds, 2)) ms -> ~$cpsA chars/sec"
    Remove-Item $tmpC -Force -ErrorAction SilentlyContinue

    # Mode B: Pure WM_CHAR background keystroke typing into multiline editor (100 chars)
    $sample100 = $cCode.Substring(0, 100)
    $swB = [Diagnostics.Stopwatch]::StartNew()
    $resB = Invoke-RestMethod "$baseUrl/computer-use" -Method Post -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes((@{
        hwnd = $hwnd; action = "type"; x = 120; y = 120; text = $sample100
    } | ConvertTo-Json)))
    $swB.Stop()
    $cpsB = [Math]::Round($sample100.Length / ($swB.Elapsed.TotalSeconds), 1)
    Write-Host "  Mode B (WM_CHAR per-char background typing, 100 chars): $($swB.ElapsedMilliseconds) ms -> $cpsB chars/sec (channel=$($resB.channel))"

    $null = Invoke-RestMethod "$baseUrl/recall" -Method Post -ContentType "application/json" -Body (@{ hwnd = $hwnd; activate = $false } | ConvertTo-Json)

    Write-Host "`n=== [2] 4399 Fruit Ninja (HTML5 Canvas) CDP Slice Speed Benchmark ==="
    $html = 'data:text/html,<canvas id="c" width="800" height="500" style="background:#111"></canvas><script>window.slices=0;window.moves=0;let down=false;const c=document.getElementById("c");c.addEventListener("mousedown",()=>{down=true});c.addEventListener("mousemove",()=>{if(down)window.moves++});c.addEventListener("mouseup",()=>{if(down){down=false;window.slices++}});</script>'
    $launch = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "launch"; browser = "chrome"; port = $cdpPort; headless = $true; url = $html
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 400

    # Benchmark 10 rapid fruit slices (6 interpolated points each)
    $swSlice = [Diagnostics.Stopwatch]::StartNew()
    for ($s = 0; $s -lt 10; $s++) {
        $y1 = 100 + ($s * 25)
        $y2 = 380 - ($s * 15)
        $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
            action = "drag"; port = $cdpPort; x = 120; y = $y1; endX = 680; endY = $y2; steps = 6
        } | ConvertTo-Json)
    }
    $swSlice.Stop()
    $sliceStats = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "eval"; port = $cdpPort; js = "window.slices + ',' + window.moves"
    } | ConvertTo-Json)
    $avgSliceMs = [Math]::Round($swSlice.ElapsedMilliseconds / 10.0, 1)
    $slicesPerSec = [Math]::Round(10.0 / $swSlice.Elapsed.TotalSeconds, 1)
    Write-Host "  10 slices total: $($swSlice.ElapsedMilliseconds) ms -> avg $avgSliceMs ms/slice ($slicesPerSec slices/sec)"
    Write-Host "  Canvas verified events (slices,mousemove_points): $($sliceStats.value)"

    # Benchmark CDP screenshot speed (5 frames)
    $swShot = [Diagnostics.Stopwatch]::StartNew()
    for ($f = 0; $f -lt 5; $f++) {
        $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
            action = "screenshot"; port = $cdpPort
        } | ConvertTo-Json)
    }
    $swShot.Stop()
    $avgShotMs = [Math]::Round($swShot.ElapsedMilliseconds / 5.0, 1)
    $fps = [Math]::Round(1000.0 / $avgShotMs, 1)
    Write-Host "  CDP Screenshot speed (5 frames avg): $avgShotMs ms/frame (~$fps FPS)"
}
finally {
    if ($sync.Form) { try { $sync.Form.BeginInvoke([Action]{ $sync.Form.Close() }) | Out-Null } catch {} }
    try { $psEditor.Dispose(); $rs.Close(); $rs.Dispose() } catch {}
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
    Get-Process chrome -ErrorAction SilentlyContinue | Where-Object { $cdpChromeBefore -notcontains $_.Id } | ForEach-Object {
        try { $_.Kill() } catch {}
    }
}
