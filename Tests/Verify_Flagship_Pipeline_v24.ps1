$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root   = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$exe    = Join-Path $root "dist\GhostStage.exe"
$port   = 18936
$base   = "http://127.0.0.1:$port"
$outDir = Join-Path $env:TEMP ("ghoststage_pipeline_v24_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $outDir | Out-Null

function Post-Json($path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress -Depth 6))
    return Invoke-RestMethod "$base$path" -Method Post -ContentType "application/json; charset=utf-8" -Body $bytes
}

$p = Start-Process $exe -ArgumentList "--port","$port","--no-pip" -PassThru
try {
    Start-Sleep -Seconds 2

    Write-Host "=== [1/3] Running Flagship Pipeline A: web_to_excel_pdf (Browser CDP -> WPS Excel -> Read-Back Verify -> PDF) ===" -ForegroundColor Cyan
    $r1 = Post-Json "/pipeline" @{
        preset    = "web_to_excel_pdf"
        cdpPort   = 9226
        headless  = $true
        outputDir = $outDir
    }
    Write-Host "  Summary: $($r1.summary)" -ForegroundColor Green
    foreach ($s in $r1.steps) {
        Write-Host "    Step $($s.stepIndex) [$($s.name)] ok=$($s.ok) verified=$($s.verified) ($($s.elapsedMs)ms): $($s.detail)"
    }
    if (-not $r1.ok -or $r1.clipboardTouched -or $r1.focusStealsDuringRun -ne 0) {
        throw "Pipeline A failed verification! ok=$($r1.ok), clip=$($r1.clipboardTouched), focus=$($r1.focusStealsDuringRun)"
    }

    Write-Host "`n=== [2/3] Running Flagship Pipeline B: keil_to_word_pdf (Keil5 Build -> WPS Word -> Read-Back -> PDF) ===" -ForegroundColor Cyan
    $keilCopy = Join-Path $outDir "HELLO"
    Copy-Item "E:\Keil5\C51\Examples\HELLO" $keilCopy -Recurse -Force
    $r2 = Post-Json "/pipeline" @{
        preset      = "keil_to_word_pdf"
        projectPath = (Join-Path $keilCopy "Hello.uvproj")
        outputDir   = $outDir
    }
    Write-Host "  Summary: $($r2.summary)" -ForegroundColor Green
    foreach ($s in $r2.steps) {
        Write-Host "    Step $($s.stepIndex) [$($s.name)] ok=$($s.ok) verified=$($s.verified) ($($s.elapsedMs)ms): $($s.detail)"
    }
    if (-not $r2.ok -or $r2.clipboardTouched) {
        throw "Pipeline B failed verification!"
    }

    Write-Host "`n=== [3/3] Verifying Panic Stop blocks /pipeline & MCP run_pipeline (423 / isError) ===" -ForegroundColor Cyan
    $null = Post-Json "/panic" @{ action="stop" }
    $blocked423 = $false
    try { Post-Json "/pipeline" @{ preset="web_to_excel_pdf" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 423) { $blocked423 = $true } }
    $mcpBlocked = (Post-Json "/mcp" @{ jsonrpc="2.0"; id=9; method="tools/call"; params=@{ name="run_pipeline"; arguments=@{ preset="web_to_excel_pdf" } } }).result.isError
    if (-not $blocked423 -or -not $mcpBlocked) { throw "Panic Stop failed to block /pipeline!" }
    Write-Host "  [PASS] /pipeline=423, MCP run_pipeline=isError" -ForegroundColor Green

    Write-Host "`n================================================================" -ForegroundColor Green
    Write-Host "  ALL GHOSTSTAGE v2.4.0 FLAGSHIP CROSS-APP PIPELINES VERIFIED!" -ForegroundColor Green
    Write-Host "================================================================" -ForegroundColor Green
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -like "*--remote-debugging-port=9226*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
}
