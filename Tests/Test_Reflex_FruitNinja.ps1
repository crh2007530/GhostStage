$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $projectDir "bin\Debug\net9.0-windows\GhostStage.exe"
$arenaFile = Join-Path $PSScriptRoot "fruit_ninja_arena.html"
$arenaUrl = "file:///" + ($arenaFile -replace '\\', '/')
$port = 18935
$baseUrl = "http://127.0.0.1:$port"
$cdpPort = 9237
$cdpChromeBefore = @(Get-Process chrome -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)

$ghostProc = $null
try {
    Write-Host "[1/4] Starting GhostStage v0.5 on port $port..."
    $ghostProc = Start-Process -FilePath $exePath -ArgumentList "--port $port --no-pip" -PassThru
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 200
        try {
            $h = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2
            if ($h.status -eq "ok") { break }
        } catch {}
    }
    Write-Host "  OK: version=$($h.version)"

    Write-Host "[2/4] Launching headless Chrome Fruit Ninja Arena on CDP port $cdpPort..."
    $launch = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "launch"; browser = "chrome"; port = $cdpPort; headless = $true; url = $arenaUrl
    } | ConvertTo-Json)
    if (-not $launch.ok) { throw "Launch failed: $($launch.message)" }
    Start-Sleep -Milliseconds 500

    # Benchmark pooled CDP slice speed (10 slices)
    $swPool = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt 10; $i++) {
        $null = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
            action = "drag"; port = $cdpPort; x = 100; y = 100; endX = 200; endY = 120; steps = 5
        } | ConvertTo-Json)
    }
    $swPool.Stop()
    Write-Host "  OK: Pooled CDP 10 slices = $($swPool.ElapsedMilliseconds) ms -> avg $([Math]::Round($swPool.ElapsedMilliseconds / 10.0, 1)) ms/slice"

    Write-Host "[3/4] Starting System 1 ReflexEngine (fruit_ninja mode, 0 cloud LLM, 0 mouse hijack) for 4.5 seconds..."
    $startRes = Invoke-RestMethod "$baseUrl/reflex/start" -Method Post -ContentType "application/json" -Body (@{
        mode = "fruit_ninja"
        source = "cdp"
        cdpPort = $cdpPort
        intervalMs = 15
        minChroma = 65
        avoidDarkBombs = $true
        bombSafeRadius = 85
        sliceRadius = 65
        maxDurationSeconds = 10
    } | ConvertTo-Json)
    if (-not $startRes.ok) { throw "Reflex start failed: $($startRes.message)" }

    Start-Sleep -Milliseconds 4500
    $stopRes = Invoke-RestMethod "$baseUrl/reflex/stop" -Method Post
    Write-Host "  OK: Reflex stats -> frames=$($stopRes.framesProcessed), actions=$($stopRes.actionsTriggered), bombsAvoided=$($stopRes.bombsAvoided), lastVisionMs=$($stopRes.lastVisionMs)ms, lastActionMs=$($stopRes.lastActionMs)ms"

    Write-Host "[4/4] Reading real Fruit Ninja game score from Canvas..."
    $gameStats = Invoke-RestMethod "$baseUrl/browser" -Method Post -ContentType "application/json" -Body (@{
        action = "eval"; port = $cdpPort; js = "JSON.stringify(window.stats)"
    } | ConvertTo-Json)
    $parsed = $gameStats.value | ConvertFrom-Json
    Write-Host "  GAME SCORE -> SpawnedFruits=$($parsed.spawnedFruits), SlicedFruits=$($parsed.slicedFruits), SpawnedBombs=$($parsed.spawnedBombs), HitBombs=$($parsed.hitBombs), TotalSlices=$($parsed.slices)"

    if ($parsed.slicedFruits -lt 3) {
        throw "Expected ReflexEngine to slice at least 3 moving fruits, got $($parsed.slicedFruits)"
    }

    Write-Host "`nSYSTEM 1 FRUIT NINJA REFLEX TEST PASSED!" -ForegroundColor Green
}
finally {
    if ($ghostProc -and -not $ghostProc.HasExited) { try { $ghostProc.Kill() } catch {} }
    Get-Process chrome -ErrorAction SilentlyContinue | Where-Object { $cdpChromeBefore -notcontains $_.Id } | ForEach-Object {
        try { $_.Kill() } catch {}
    }
}
