$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$exe     = Join-Path $root "dist\GhostStage.exe"
$port    = 18939
$base    = "http://127.0.0.1:$port"
$outDir  = Join-Path $env:TEMP ("ghoststage_v30_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$midDir  = Join-Path $outDir "midrun_panic"
New-Item -ItemType Directory -Path $outDir, $midDir | Out-Null

$p = Start-Process $exe -ArgumentList "--port","$port","--no-pip" -PassThru
try {
    Start-Sleep -Seconds 2

    # 1. Version & Public Health
    $fv = (Get-Item $exe).VersionInfo.FileVersion
    $h  = Invoke-RestMethod "$base/health"
    if ($fv -ne "3.0.0.0" -or $h.version -ne "3.0.0" -or -not $h.authRequired) {
        throw "Version/Auth health mismatch: fv=$fv, ver=$($h.version), auth=$($h.authRequired)"
    }
    Write-Host "[PASS] 1. Version 3.0.0 Unified & Auth Enabled" -ForegroundColor Green

    # 2. Local Bearer Token Enforcement (401 without token / wrong token) + CSRF (403)
    $noAuth401 = $false
    try { Invoke-RestMethod "$base/windows" | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $noAuth401 = $true } }
    $badAuth401 = $false
    try { Invoke-RestMethod "$base/windows" -Headers @{ Authorization = "Bearer wrong_token" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $badAuth401 = $true } }
    $csrf403 = $false
    try { Invoke-RestMethod "$base/health" -Headers @{ Origin = "https://evil.example.com" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $csrf403 = $true } }

    $tokenFile = Join-Path $env:LOCALAPPDATA "GhostStage\auth.token"
    $token = (Get-Content $tokenFile -Raw).Trim()
    $authHeaders = @{ Authorization = "Bearer $token" }
    $mi = Invoke-RestMethod "$base/mcp" -Method Post -Headers $authHeaders -ContentType "application/json" -Body '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}'
    if (-not $noAuth401 -or -not $badAuth401 -or -not $csrf403 -or $mi.result.serverInfo.version -ne "3.0.0") {
        throw "Security check failed! noAuth=$noAuth401, badAuth=$badAuth401, csrf=$csrf403, mcpVer=$($mi.result.serverInfo.version)"
    }
    Write-Host "[PASS] 2. Security Boundary: NoAuth=401, BadAuth=401, CSRF=403, AuthToken=200 (MCP 3.0.0)" -ForegroundColor Green

    function Post-Auth($path, $obj) {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress -Depth 6))
        return Invoke-RestMethod "$base$path" -Method Post -Headers $authHeaders -ContentType "application/json; charset=utf-8" -Body $bytes
    }

    # 3. Negative Test: Blank / Header-Only PDF MUST BE REJECTED
    $fakePdf = Join-Path $outDir "blank_fake.pdf"
    [IO.File]::WriteAllText($fakePdf, ("%PDF-1.4`n" + (" " * 1200) + "`n%%EOF"))
    $blankRejected = $false
    try { Post-Auth "/verify/pdf" @{ filePath = $fakePdf } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 400) { $blankRejected = $true } }
    if (-not $blankRejected) { throw "Blank/fake PDF was NOT rejected!" }
    Write-Host "[PASS] 3. Negative Verifier Test: Blank/Header-Only PDF strictly rejected (400)" -ForegroundColor Green

    # 4. Flagship Pipeline 1: web_to_excel_pdf (ALL cells strictly verified + 50ms FG sampler + non-empty PDF)
    $r1 = Post-Auth "/pipeline" @{ preset="web_to_excel_pdf"; cdpPort=9226; headless=$true; outputDir=$outDir }
    Write-Host "  [Pipeline 1] $($r1.summary)" -ForegroundColor Cyan
    if (-not $r1.ok -or $r1.clipboardTouched -or $r1.foregroundWindowSwitches -ne 0) {
        throw "Pipeline 1 failed: ok=$($r1.ok), clip=$($r1.clipboardTouched), fgSwitches=$($r1.foregroundWindowSwitches)"
    }
    Write-Host "[PASS] 4. Pipeline 1 (web_to_excel_pdf): ALL cells exact match, non-empty PDF, fgSwitches=0, clipTouched=False" -ForegroundColor Green

    # 5. Flagship Pipeline 2: web_to_word_pdf
    $r2 = Post-Auth "/pipeline" @{ preset="web_to_word_pdf"; cdpPort=9226; headless=$true; outputDir=$outDir }
    Write-Host "  [Pipeline 2] $($r2.summary)" -ForegroundColor Cyan
    if (-not $r2.ok -or $r2.clipboardTouched -or $r2.foregroundWindowSwitches -ne 0) {
        throw "Pipeline 2 failed: ok=$($r2.ok), clip=$($r2.clipboardTouched), fgSwitches=$($r2.foregroundWindowSwitches)"
    }
    Write-Host "[PASS] 5. Pipeline 2 (web_to_word_pdf): title+body+marker verified, non-empty PDF, fgSwitches=0, clipTouched=False" -ForegroundColor Green

    # 6. Flagship Pipeline 3: keil_to_word_pdf
    $keilCopy = Join-Path $outDir "HELLO"
    Copy-Item "E:\Keil5\C51\Examples\HELLO" $keilCopy -Recurse -Force
    $r3 = Post-Auth "/pipeline" @{ preset="keil_to_word_pdf"; projectPath=(Join-Path $keilCopy "Hello.uvproj"); outputDir=$outDir }
    Write-Host "  [Pipeline 3] $($r3.summary)" -ForegroundColor Cyan
    if (-not $r3.ok -or $r3.clipboardTouched -or $r3.foregroundWindowSwitches -ne 0) {
        throw "Pipeline 3 failed: ok=$($r3.ok), clip=$($r3.clipboardTouched), fgSwitches=$($r3.foregroundWindowSwitches)"
    }
    Write-Host "[PASS] 6. Pipeline 3 (keil_to_word_pdf): Keil 0 errors -> Word verified -> non-empty PDF, fgSwitches=0, clipTouched=False" -ForegroundColor Green

    # 7. TRUE Mid-Run Panic Stop Truncation Test
    $midJob = Start-Job -ArgumentList $base, $token, $midDir -ScriptBlock {
        param($base, $token, $midDir)
        $hdr = @{ Authorization = "Bearer $token" }
        $bytes = [Text.Encoding]::UTF8.GetBytes((@{ preset="web_to_excel_pdf"; cdpPort=9226; headless=$true; outputDir=$midDir } | ConvertTo-Json -Compress))
        try {
            return Invoke-RestMethod "$base/pipeline" -Method Post -Headers $hdr -ContentType "application/json; charset=utf-8" -Body $bytes
        } catch {
            if ($_.ErrorDetails -and $_.ErrorDetails.Message) {
                return ($_.ErrorDetails.Message | ConvertFrom-Json)
            }
            $sr = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
            return ($sr.ReadToEnd() | ConvertFrom-Json)
        }
    }
    Start-Sleep -Milliseconds 3500
    $null = Post-Auth "/panic" @{ action="stop" }
    $midRes = Wait-Job $midJob | Receive-Job
    Remove-Job $midJob -Force

    $midPdfExists = Test-Path (Join-Path $midDir "Pipeline_WebReport.pdf")
    $unlock403 = $false
    try { Post-Auth "/panic" @{ action="unlock" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $unlock403 = $true } }

    if (-not $midRes.abortedByPanic -or $midPdfExists -or -not $unlock403) {
        throw "Mid-run panic truncation failed! aborted=$($midRes.abortedByPanic), midPdfExists=$midPdfExists, unlock403=$unlock403, summary=$($midRes.summary)"
    }
    Write-Host "[PASS] 7. TRUE Mid-Run Panic Stop Truncation: abortedByPanic=True, stepsPassed=$($midRes.stepsPassed)/4, PDF NOT created, HTTP unlock=403" -ForegroundColor Green

    Write-Host "`n====================================================================" -ForegroundColor Green
    Write-Host "  ALL 7/7 GHOSTSTAGE v3.0.0 COMPLETE ACCEPTANCE CHECKS PASSED!" -ForegroundColor Green
    Write-Host "====================================================================" -ForegroundColor Green
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -like "*--remote-debugging-port=9226*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
}
