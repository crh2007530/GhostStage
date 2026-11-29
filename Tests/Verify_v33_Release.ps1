$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$exe     = Join-Path $root "dist\GhostStage.exe"
$port    = 18943
$mobPort = $port + 1
$base    = "http://127.0.0.1:$port"
$outDir  = Join-Path $env:TEMP ("ghoststage_v33_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$midDir  = Join-Path $outDir "midrun_panic"
New-Item -ItemType Directory -Path $outDir, $midDir | Out-Null

$p = Start-Process $exe -ArgumentList "--port","$port","--no-pip" -PassThru
try {
    Start-Sleep -Seconds 2

    # 1. Version, Auth & NTFS ACL honesty check
    $fv = (Get-Item $exe).VersionInfo.FileVersion
    $h  = Invoke-RestMethod "$base/health"
    if ($fv -ne "3.3.0.0" -or $h.version -ne "3.3.0" -or -not $h.authRequired -or -not $h.aclRestricted) {
        throw "Health/Version/ACL check failed: fv=$fv, ver=$($h.version), auth=$($h.authRequired), acl=$($h.aclRestricted), warn=$($h.aclWarning)"
    }
    Write-Host "[PASS] 1. Version 3.3.0 Unified + Auth Enabled + NTFS ACL Restricted" -ForegroundColor Green

    # 2. Auth Boundary (401) + CSRF (403) + MCP Version (3.3.0)
    $noAuth401 = $false
    try { Invoke-RestMethod "$base/windows" | Out-Null } catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $noAuth401 = $true } }
    $badAuth401 = $false
    try { Invoke-RestMethod "$base/windows" -Headers @{ Authorization = "Bearer invalid" } | Out-Null } catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $badAuth401 = $true } }
    $csrf403 = $false
    try { Invoke-RestMethod "$base/health" -Headers @{ Origin = "https://evil.example.com" } | Out-Null } catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $csrf403 = $true } }

    $token = (Get-Content (Join-Path $env:LOCALAPPDATA "GhostStage\auth.token") -Raw).Trim()
    $hdr = @{ Authorization = "Bearer $token" }
    function Post-Auth($path, $obj) {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress -Depth 8))
        return Invoke-RestMethod "$base$path" -Method Post -Headers $hdr -ContentType "application/json; charset=utf-8" -Body $bytes
    }

    $mi = Post-Auth "/mcp" @{ jsonrpc="2.0"; id=1; method="initialize"; params=@{} }
    if (-not $noAuth401 -or -not $badAuth401 -or -not $csrf403 -or $mi.result.serverInfo.version -ne "3.3.0") {
        throw "Security/MCP check failed! noAuth401=$noAuth401, badAuth401=$badAuth401, csrf403=$csrf403, mcpVer=$($mi.result.serverInfo.version)"
    }
    Write-Host "[PASS] 2. Security Boundary: NoAuth=401, BadAuth=401, CSRF=403, MCP=3.3.0" -ForegroundColor Green

    # 3. Mobile Port OFF by default + GET /quota returns all 3 AIs
    $tcp = New-Object System.Net.Sockets.TcpClient
    $mobOpen = $false
    try {
        $iar = $tcp.BeginConnect("127.0.0.1", $mobPort, $null, $null)
        if ($iar.AsyncWaitHandle.WaitOne(400, $false) -and $tcp.Connected) {
            $mobOpen = $true
        }
    } catch { } finally { $tcp.Dispose() }
    if ($mobOpen) { throw "Mobile port $mobPort is listening by default! Expected OFF unless opted in." }

    $q = Invoke-RestMethod "$base/quota" -Headers $hdr
    if (-not $q.ok -or -not $q.quota.deepSeek.engine -or -not $q.quota.gpt.engine -or -not $q.quota.antigravity.engine) {
        throw "GET /quota failed to return all 3 AIs! Response: $($q | ConvertTo-Json -Compress -Depth 5)"
    }
    Write-Host "[PASS] 3. Mobile Port ($mobPort) OFF by default + GET /quota returned 3 AIs ($($q.quota.deepSeek.engine), $($q.quota.gpt.engine), $($q.quota.antigravity.engine))" -ForegroundColor Green

    # 4. Hard Negative Test: Comment-Forged PDF with fake '/Type /Page stream endstream' MUST FAIL (400)
    $forgedPdf = Join-Path $outDir "forged_comment.pdf"
    [IO.File]::WriteAllText($forgedPdf, ("%PDF-1.4`n% /Type /Page stream`n" + ("A" * 1200) + "`nendstream`n%%EOF"))
    $forgedRejected = $false
    try { Post-Auth "/verify/pdf" @{ filePath = $forgedPdf } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 400) { $forgedRejected = $true } }
    if (-not $forgedRejected) { throw "Forged comment PDF was NOT rejected!" }
    Write-Host "[PASS] 4. Structural PDF Verifier: Comment-forged fake PDF strictly rejected (400)" -ForegroundColor Green

    # 5. Arbitrary Custom Declarative Steps Pipeline (4 steps)
    $customHtml = "data:text/html;charset=utf-8," + [Uri]::EscapeDataString("<html><head><title>Custom Declarative Proof v3.3</title></head><body><p>Arbitrary multi-step cross-app handoff verified.</p><table><tr><td>ColA</td><td>ColB</td><td>ColC</td><td>ColD</td></tr><tr><td>100%</td><td>ZeroHijack</td><td>Exact</td><td>OK</td></tr></table></body></html>")
    $rCustom = Post-Auth "/pipeline" @{
        name      = "arbitrary_custom_4step"
        outputDir = $outDir
        steps     = @(
            @{ type="browser_extract"; url=$customHtml; cdpPort=9226; headless=$true },
            @{ type="wps_excel_write_verify"; filePath="{{outputDir}}\CustomFlow.xlsx"; includeExtractedRows=$true; cells=@{ A1="{{title}}"; B1="{{date}}" } },
            @{ type="wps_word_write_verify"; filePath="{{outputDir}}\CustomFlow.docx"; text="{{title}}`r`n{{body}}`r`nRunStamp={{timestamp}}" },
            @{ type="wps_export_pdf_verify"; sourceType="word"; pdfPath="{{outputDir}}\CustomFlow.pdf" }
        )
    }
    Write-Host "  [Custom 4-Step] $($rCustom.summary)" -ForegroundColor Cyan
    if (-not $rCustom.ok -or -not $rCustom.integrityPassed) { throw "Custom declarative steps pipeline failed!" }
    Write-Host "[PASS] 5. Arbitrary Declarative Custom Pipeline (4 steps): integrityPassed=True" -ForegroundColor Green

    # 6. Auto-discovered Keil Pipeline (gracefully skipped if absent)
    $kStatus = Post-Auth "/keil/build" @{ action="status" }
    if ($kStatus.installed -and $kStatus.hasC51) {
        $keilRoot = Split-Path -Parent (Split-Path -Parent $kStatus.uv4Path)
        $sampleDir = Join-Path $keilRoot "C51\Examples\HELLO"
        if (Test-Path $sampleDir) {
            $keilCopy = Join-Path $outDir "HELLO"
            Copy-Item $sampleDir $keilCopy -Recurse -Force
            $r3 = Post-Auth "/pipeline" @{ preset="keil_to_word_pdf"; projectPath=(Join-Path $keilCopy "Hello.uvproj"); outputDir=$outDir }
            if (-not $r3.ok -or -not $r3.integrityPassed) { throw "Keil pipeline failed!" }
            Write-Host "[PASS] 6. Auto-Discovered Keil5 Pipeline (keil_to_word_pdf): PASSED, integrityPassed=True" -ForegroundColor Green
        } else {
            Write-Host "[SKIP] 6. Keil5 HELLO sample not found (gracefully skipped)" -ForegroundColor Yellow
        }
    } else {
        Write-Host "[SKIP] 6. Keil5 not installed on this machine (gracefully skipped)" -ForegroundColor Yellow
    }

    # 7. State-Confirmed Mid-Run Panic Stop Truncation
    $midJob = Start-Job -ArgumentList $base, $token, $midDir -ScriptBlock {
        param($base, $token, $midDir)
        $hdr = @{ Authorization = "Bearer $token" }
        $bytes = [Text.Encoding]::UTF8.GetBytes((@{ preset="web_to_excel_pdf"; cdpPort=9226; headless=$true; outputDir=$midDir } | ConvertTo-Json -Compress))
        try {
            return Invoke-RestMethod "$base/pipeline" -Method Post -Headers $hdr -ContentType "application/json; charset=utf-8" -Body $bytes
        } catch {
            if ($_.ErrorDetails -and $_.ErrorDetails.Message) { return ($_.ErrorDetails.Message | ConvertFrom-Json) }
            $sr = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
            return ($sr.ReadToEnd() | ConvertFrom-Json)
        }
    }

    $confirmedRunning = $false
    for ($i = 0; $i -lt 50; $i++) {
        Start-Sleep -Milliseconds 150
        $tList = (Post-Auth "/task" @{ action="list" }).tasks
        $activePipe = $tList | Where-Object { $_.taskId -eq "pipe_web_excel_pdf" -and $_.state -eq "running" }
        if ($activePipe) { $confirmedRunning = $true; break }
    }
    if (-not $confirmedRunning) { throw "Failed to confirm pipeline entered running state!" }
    $null = Post-Auth "/panic" @{ action="stop" }
    $midRes = Wait-Job $midJob | Receive-Job
    Remove-Job $midJob -Force

    $midPdfExists = Test-Path (Join-Path $midDir "Pipeline_WebReport.pdf")
    $unlock403 = $false
    try { Post-Auth "/panic" @{ action="unlock" } | Out-Null } catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $unlock403 = $true } }
    if (-not $midRes.abortedByPanic -or $midPdfExists -or -not $unlock403) {
        throw "State-confirmed mid-run panic failed! aborted=$($midRes.abortedByPanic), pdfExists=$midPdfExists, unlock403=$unlock403"
    }
    Write-Host "[PASS] 7. State-Confirmed Mid-Run Panic Stop: confirmedRunning=True -> abortedByPanic=True, stepsPassed=$($midRes.stepsPassed)/4, PDF NOT created, HTTP unlock=403" -ForegroundColor Green

    Write-Host "`n==========================================================================" -ForegroundColor Green
    Write-Host "  ALL GHOSTSTAGE v3.3.0 RELEASE ACCEPTANCE CHECKS PASSED!" -ForegroundColor Green
    Write-Host "==========================================================================" -ForegroundColor Green
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -like "*--remote-debugging-port=9226*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
}
