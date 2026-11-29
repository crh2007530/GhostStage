$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows\GhostStage.exe"
$port = 18939
$baseUrl = "http://127.0.0.1:$port"
$cdpPort = 9239
$cdpChromeBefore = @(Get-Process chrome -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)

$ghostProc = $null
try {
    Write-Host "[1/6] Starting GhostStage v1.0 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 200
        try {
            $h = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2
            if ($h.status -eq "ok") { break }
        } catch {}
    }
    if ($h.version -ne "1.0.0") { throw "Expected version 1.0.0, got $($h.version)" }
    Write-Host "  OK: version=$($h.version), monitors=$($h.monitorCount), hasSecondary=$($h.hasSecondaryMonitor), panicLocked=$($h.panicLocked)"

    Write-Host "[2/6] Testing smart_dispatch auto-routing (Keil / SolidWorks / Proteus)..."
    $kRes = Invoke-RestMethod "$baseUrl/smart" -Method Post -ContentType "application/json" -Body (@{ target="keil"; action="status" } | ConvertTo-Json)
    if ($kRes.routedEngine -ne "keil_build" -or -not $kRes.result.installed) { throw "Keil smart route failed!" }
    Write-Host "  OK: smart(keil) -> $($kRes.routedEngine), UV4=$($kRes.result.uv4Path), C51=$($kRes.result.hasC51), ARM=$($kRes.result.hasArm)"

    $swRes = Invoke-RestMethod "$baseUrl/smart" -Method Post -ContentType "application/json" -Body (@{ target="solidworks"; action="status" } | ConvertTo-Json)
    if ($swRes.routedEngine -ne "solidworks" -or -not $swRes.result.installed) { throw "SolidWorks smart route failed!" }
    Write-Host "  OK: smart(solidworks) -> $($swRes.routedEngine), installed=$($swRes.result.installed)"

    $pRes = Invoke-RestMethod "$baseUrl/smart" -Method Post -ContentType "application/json" -Body (@{ target="proteus"; action="status" } | ConvertTo-Json)
    Write-Host "  OK: smart(proteus) -> $($pRes.routedEngine), running=$($pRes.result.running)"

    Write-Host "[3/6] Testing System 1 Reflex watch_color (#22C55E green button auto-snipe)..."
    $btnHtml = Join-Path $env:TEMP "ghoststage_watch_color.html"
    @'
<!DOCTYPE html><html><body style="margin:0;background:#1e222b;">
<button id="buy" style="position:absolute;left:220px;top:160px;width:220px;height:80px;background:#444;color:#fff;font-size:20px;border:none;" onclick="window.sniped=true;this.innerText='SNIPED!';">WAIT...</button>
<script>
window.sniped = false;
setTimeout(() => { const b = document.getElementById('buy'); b.style.background = '#22C55E'; b.innerText = 'BUY NOW'; }, 700);
</script></body></html>
'@ | Set-Content -Path $btnHtml -Encoding UTF8
    $btnUrl = "file:///" + ($btnHtml -replace '\\', '/')

    $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action="launch"; browser="chrome"; port=$cdpPort; headless=$true; url=$btnUrl
    } | ConvertTo-Json)
    Start-Sleep -Milliseconds 300

    $null = Invoke-RestMethod "$baseUrl/reflex/start" -Method Post -ContentType "application/json" -Body (@{
        mode="watch_color"; source="cdp"; cdpPort=$cdpPort; targetHexColor="#22C55E"; colorTolerance=35; stopAfterFirstTrigger=$true; intervalMs=20; maxDurationSeconds=6
    } | ConvertTo-Json)

    Start-Sleep -Milliseconds 1800
    $ev = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action="eval"; port=$cdpPort; js="window.sniped"
    } | ConvertTo-Json)
    $rst = Invoke-RestMethod "$baseUrl/reflex/status"
    if ($ev.value -ne $true) { throw "watch_color failed to snipe the green button! status=$($rst.lastStatus)" }
    Write-Host "  OK: watch_color sniped #22C55E button automatically! vision=$($rst.lastVisionMs)ms, status=$($rst.lastStatus)"
    Remove-Item $btnHtml -Force -ErrorAction SilentlyContinue

    Write-Host "[4/6] Testing Global Panic Stop & Unlock..."
    $p1 = Invoke-RestMethod "$baseUrl/panic" -Method Post -ContentType "application/json" -Body '{"action":"stop"}'
    if (-not $p1.panicLocked) { throw "Panic lock did not engage!" }
    $blocked = $false
    try {
        $null = Invoke-RestMethod "$baseUrl/smart" -Method Post -ContentType "application/json" -Body '{"target":"keil","action":"status"}'
    } catch {
        $blocked = $true
    }
    if (-not $blocked) { throw "Expected panic lock to block /smart!" }
    $p2 = Invoke-RestMethod "$baseUrl/panic" -Method Post -ContentType "application/json" -Body '{"action":"unlock"}'
    if ($p2.panicLocked) { throw "Panic unlock failed!" }
    Write-Host "  OK: Panic Stop blocked background actions (HTTP 423) and unlocked cleanly."

    Write-Host "[5/6] Verifying live ActivityLog (/logs)..."
    $logs = (Invoke-RestMethod "$baseUrl/logs").logs
    if ($logs.Count -lt 4) { throw "Expected >= 4 audit log entries, got $($logs.Count)" }
    Write-Host "  OK: ActivityLog recorded $($logs.Count) live entries (latest: $($logs[0].engine)/$($logs[0].action))"

    Write-Host "[6/6] Verifying MCP v1.0 tool count (expected 17 tools)..."
    $mcp = Invoke-RestMethod "$baseUrl/mcp" -Method Post -ContentType "application/json" -Body '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
    if ($mcp.result.tools.Count -lt 17) { throw "Expected 17 MCP tools, got $($mcp.result.tools.Count)" }
    Write-Host "  OK: MCP exposes $($mcp.result.tools.Count) tools!"

    Write-Host "`nALL v1.0 END-TO-END TESTS PASSED!" -ForegroundColor Green
}
finally {
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
    Get-Process chrome -ErrorAction SilentlyContinue | Where-Object { $cdpChromeBefore -notcontains $_.Id } | ForEach-Object {
        try { $_.Kill() } catch {}
    }
}
