$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$exe     = Join-Path $root "dist\GhostStage.exe"
$port    = 18931
$cdpPort = 9225
$base    = "http://127.0.0.1:$port"
$tmpDir  = Join-Path $env:TEMP ("ghoststage_verify_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $tmpDir | Out-Null

$csprojPath = Join-Path $root "GhostStage.csproj"
[xml]$csproj = Get-Content -Path $csprojPath -Raw -Encoding UTF8
$expectedVersion = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
$expectedFileVersion = ($csproj.Project.PropertyGroup.FileVersion | Where-Object { $_ } | Select-Object -First 1)
$expectedVersion = if ([string]::IsNullOrWhiteSpace($expectedVersion)) { "3.3.0" } else { $expectedVersion.Trim() }
$expectedFileVersion = if ([string]::IsNullOrWhiteSpace($expectedFileVersion)) { "$expectedVersion.0" } else { $expectedFileVersion.Trim() }

$script:authHeaders = @{}
function Resolve-AuthHeaders($health) {
    if ($health -and $health.PSObject.Properties["authRequired"] -and -not $health.authRequired) {
        return @{}
    }
    $token = $env:GHOSTSTAGE_AUTH_TOKEN
    if ([string]::IsNullOrWhiteSpace($token)) {
        $tokenPath = Join-Path $env:LOCALAPPDATA "GhostStage\auth.token"
        if (Test-Path $tokenPath) {
            $token = (Get-Content -Path $tokenPath -Raw -Encoding UTF8).Trim()
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($token)) {
        return @{ Authorization = "Bearer $token" }
    }
    return @{}
}

function Get-Json($path) {
    return Invoke-RestMethod "$base$path" -Method Get -Headers $script:authHeaders
}

function Post-Json($path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Compress -Depth 6))
    return Invoke-RestMethod "$base$path" -Method Post -Headers $script:authHeaders -ContentType "application/json; charset=utf-8" -Body $bytes
}

$results = [System.Collections.Generic.List[object]]::new()
function Record($name, $ok, $detail) {
    $results.Add([pscustomobject]@{ Module = $name; Status = $(if ($ok) { "PASS" } else { "FAIL" }); Detail = $detail })
    $color = if ($ok) { "Green" } else { "Red" }
    Write-Host "[$($results[$results.Count-1].Status)] $name -> $detail" -ForegroundColor $color
    if (-not $ok) { throw "Verification failed on $name : $detail" }
}

$gsProc = Start-Process $exe -ArgumentList "--port", "$port", "--no-pip" -PassThru
$ocrWinProc = $null
try {
    Start-Sleep -Seconds 2

    # 1. Version & Security Baseline
    $fv = (Get-Item $exe).VersionInfo.FileVersion
    $h  = Invoke-RestMethod "$base/health"
    $script:authHeaders = Resolve-AuthHeaders $h
    $mi = Post-Json "/mcp" @{ jsonrpc="2.0"; id=1; method="initialize"; params=@{} }
    $verOk = ($fv -eq $expectedFileVersion -and $h.version -eq $expectedVersion -and $mi.result.serverInfo.version -eq $expectedVersion)
    Record "1. Version Unified" $verOk "EXE=$fv, /health=$($h.version), MCP=$($mi.result.serverInfo.version) (expected $expectedVersion)"

    $csrf403 = $false
    try { Invoke-RestMethod "$base/health" -Headers @{ Origin="https://evil.example.com" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $csrf403 = $true } }
    $ps403 = $false
    try { Post-Json "/photoshop" @{ script="alert(1)" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $ps403 = $true } }
    $authGateOk = $true
    $authDetail = "Auth=off"
    if ($h.authRequired) {
        $authGateOk = $false
        try { Invoke-RestMethod "$base/windows" | Out-Null }
        catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $authGateOk = $true } }
        $authDetail = "Bearer401=$authGateOk"
    }
    Record "2. CSRF & Attack Surface" ($csrf403 -and $ps403 -and $authGateOk) "Cross-Origin=403, /photoshop=403, $authDetail"

    # 2. Chrome CDP + Strict Tab Binding
    $arenaUri = "file:///" + ((Join-Path $root "Tests\fruit_ninja_arena.html") -replace '\\','/')
    $launch = Post-Json "/browser" @{ action="launch"; browser="chrome"; port=$cdpPort; headless=$true; url=$arenaUri }
    Start-Sleep -Milliseconds 1200
    $tabs = (Post-Json "/browser" @{ action="list_tabs"; port=$cdpPort }).tabs
    $tabId = $tabs[0].id
    $eval = Post-Json "/browser" @{ action="eval"; port=$cdpPort; tabId=$tabId; js="document.title" }
    $badTab = Post-Json "/browser" @{ action="eval"; port=$cdpPort; tabId="nonexistent-tab-999"; js="1+1" }
    Record "3. Chrome CDP + Strict TabId" ($eval.ok -and -not $badTab.ok) "title='$($eval.value)', invalidTabRejected=$(-not $badTab.ok)"

    # 3. System 1 Reflex Engine (Fruit Ninja on CDP)
    $rxStart = Post-Json "/reflex/start" @{ mode="fruit_ninja"; source="cdp"; cdpPort=$cdpPort; tabId=$tabId; intervalMs=20; minChroma=65; avoidDarkBombs=$true; maxDurationSeconds=5 }
    Start-Sleep -Seconds 3
    $rxStop = Post-Json "/reflex/stop" @{}
    Record "4. System 1 Reflex (CDP)" ($rxStart.ok -and $rxStop.framesProcessed -gt 0) "frames=$($rxStop.framesProcessed), actions=$($rxStop.actionsTriggered), vision=$($rxStop.lastVisionMs)ms"

    # 4. WPS Word + Excel + PDF + FileTimeMachine Read-Back & Restore
    $docx = Join-Path $tmpDir "verify_word.docx"
    $xlsx = Join-Path $tmpDir "verify_excel.xlsx"
    $pdf  = Join-Path $tmpDir "verify_excel.pdf"

    $wCreate = Post-Json "/wps/word" @{ action="create_and_write"; filePath=$docx; text="GhostStage v$expectedVersion E2E Verified" }
    $wRead   = Post-Json "/wps/word" @{ action="read_text"; filePath=$docx }
    $wordOk  = $wCreate.ok -and ($wRead.text -like "*GhostStage v$expectedVersion E2E Verified*")
    Record "5. WPS Word COM Read-Back" $wordOk "channel=$($wCreate.channel), fileSize=$((Get-Item $docx).Length)B"

    $null = Post-Json "/wps/excel" @{ action="create_and_write"; filePath=$xlsx; cell="A1"; value="V1_ORIGINAL" }
    $null = Post-Json "/wps/excel" @{ action="write_cell"; filePath=$xlsx; cell="A1"; value="V2_MODIFIED" }
    $exp  = Post-Json "/wps/excel" @{ action="export_pdf"; filePath=$xlsx; exportPdfPath=$pdf }
    $pdfOk = $exp.ok -and (Test-Path $pdf) -and ((Get-Item $pdf).Length -gt 1000)

    $bks = (Get-Json "/backups").backups | Where-Object { $_.originalPath -eq $xlsx }
    $latestBk = $bks | Select-Object -First 1
    if (-not $latestBk -or [string]::IsNullOrWhiteSpace($latestBk.backupId)) {
        throw "No backupId found for '$xlsx'; aborting restore to avoid restoring global latest backup."
    }
    $rest = Post-Json "/backups/restore" @{ backupId=$latestBk.backupId }
    $afterRestore = Post-Json "/wps/excel" @{ action="read_cell"; filePath=$xlsx; cell="A1" }
    $excelOk = $pdfOk -and $rest.ok -and ($afterRestore.value -eq "V1_ORIGINAL")
    Record "6. WPS Excel + PDF + TimeMachine" $excelOk "pdfSize=$((Get-Item $pdf).Length)B, restoredA1='$($afterRestore.value)'"

    # 5. Keil uVision5 Headless Build
    $keilDir = Join-Path $tmpDir "HELLO"
    Copy-Item "E:\Keil5\C51\Examples\HELLO" $keilDir -Recurse -Force
    $uvproj = Join-Path $keilDir "Hello.uvproj"
    $kBuild = Post-Json "/keil/build" @{ action="build"; projectPath=$uvproj; rebuild=$true }
    Record "7. Keil uVision5 Headless Build" ($kBuild.ok -and $kBuild.errors -eq 0) "exit=$($kBuild.exitCode), errors=$($kBuild.errors), warnings=$($kBuild.warnings), elapsed=$($kBuild.elapsedMs)ms"

    # 6. Proteus 8.17 Status Check
    $pStat = Post-Json "/proteus" @{ action="status" }
    Record "8. Proteus Control Interface" ($pStat.ok) "running=$($pStat.running)"

    # 7. Zero-UIA Custom App + Windows Offline OCR + AppMap Cache
    $ocrScript = Join-Path $tmpDir "ocr_target.ps1"
    $clickLog  = Join-Path $tmpDir "ocr_clicks.txt"
    @"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
`$script:clicks = 0
`$f = New-Object System.Windows.Forms.Form
`$f.Text = 'GhostStage_OCR_Verify_23'
`$f.Size = New-Object System.Drawing.Size(420, 240)
`$f.StartPosition = 'Manual'
`$f.Location = New-Object System.Drawing.Point(120, 120)
`$f.BackColor = [System.Drawing.Color]::White
`$f.Add_Paint({
    param(`$s, `$e)
    `$brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(30, 64, 175))
    `$e.Graphics.FillRectangle(`$brush, 90, 75, 220, 64)
    `$font = New-Object System.Drawing.Font('Segoe UI', 18, [System.Drawing.FontStyle]::Bold)
    `$e.Graphics.DrawString('EXECUTE', `$font, [System.Drawing.Brushes]::White, 135, 92)
})
`$f.Add_MouseDown({
    param(`$s, `$e)
    if (`$e.X -ge 90 -and `$e.X -le 310 -and `$e.Y -ge 75 -and `$e.Y -le 139) {
        `$script:clicks++
        Set-Content -Path '$clickLog' -Value `$script:clicks
    }
})
[System.Windows.Forms.Application]::Run(`$f)
"@ | Set-Content -Path $ocrScript -Encoding UTF8

    $ocrWinProc = Start-Process powershell -ArgumentList "-NoProfile","-ExecutionPolicy","Bypass","-File",$ocrScript -PassThru
    $targetWin = $null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 300
        $targetWin = (Get-Json "/windows").windows | Where-Object { $_.title -eq "GhostStage_OCR_Verify_23" } | Select-Object -First 1
        if ($targetWin) { break }
    }
    $null = Post-Json "/stage" @{ hwnd = [long]$targetWin.hwnd }
    Start-Sleep -Milliseconds 300
    $r1 = Post-Json "/fast-act" @{ hwnd=[long]$targetWin.hwnd; action="click"; intent="EXECUTE" }
    Start-Sleep -Milliseconds 250
    $r2 = Post-Json "/fast-act" @{ hwnd=[long]$targetWin.hwnd; action="click"; intent="EXECUTE" }
    Start-Sleep -Milliseconds 250
    $clickCount = if (Test-Path $clickLog) { [int](Get-Content $clickLog -Raw).Trim() } else { 0 }
    Record "9. Zero-UIA Offline OCR + AppMap" ($r1.ok -and $r2.ok -and $r2.fromCache -and $clickCount -ge 2) "1st=$($r1.channel)($($r1.elapsedMs)ms), 2nd=cache($($r2.elapsedMs)ms), realClicks=$clickCount"

    # 8. Unified Panic Stop (423) & Local-Only Unlock (403)
    $null = Post-Json "/panic" @{ action="stop" }
    $blockedAll = $true
    foreach ($ep in @("/browser", "/wps/word", "/act", "/keil/build")) {
        $got423 = $false
        try { Post-Json $ep @{} | Out-Null }
        catch { if ($_.Exception.Response.StatusCode.value__ -eq 423) { $got423 = $true } }
        if (-not $got423) { $blockedAll = $false }
    }
    $mcpBlocked = (Post-Json "/mcp" @{ jsonrpc="2.0"; id=2; method="tools/call"; params=@{ name="wps_excel"; arguments=@{ action="read_cell" } } }).result.isError
    $unlock403 = $false
    try { Post-Json "/panic" @{ action="unlock" } | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 403) { $unlock403 = $true } }
    Record "10. Unified Panic Stop & Local Unlock" ($blockedAll -and $mcpBlocked -and $unlock403) "REST=423, MCP=isError, HTTPUnlock=403"

    Write-Host "`n============================================================" -ForegroundColor Green
    Write-Host "  ALL 10/10 GHOSTSTAGE v$expectedVersion E2E CHECKS PASSED!" -ForegroundColor Green
    Write-Host "============================================================" -ForegroundColor Green
}
finally {
    if ($ocrWinProc -and -not $ocrWinProc.HasExited) { Stop-Process -Id $ocrWinProc.Id -Force -ErrorAction SilentlyContinue }
    if ($gsProc -and -not $gsProc.HasExited) { Stop-Process -Id $gsProc.Id -Force -ErrorAction SilentlyContinue }
    Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -like "*--remote-debugging-port=$cdpPort*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
}
