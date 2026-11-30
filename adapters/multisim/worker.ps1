param([Parameter(Mandatory)][string]$Output, [Parameter(Mandatory)][string]$Executable,
    [string]$ProjectInspector)
$ErrorActionPreference = 'Stop'
$app = $null
$temporarySource = $null
try {
    $app = New-Object -ComObject MultisimInterface.MultisimApp
    $app.Path = $Executable
    $app.LogFile = Join-Path $Output 'startup.log'
    $app.Connect()
    if (!$app.IsConnected) { throw 'Multisim did not connect.' }
    $source = Join-Path $Output 'divider.cir'
    $reopened = $false
    if ($ProjectInspector) {
        $candidate = $app.OpenFile((Join-Path $Output 'candidate.ms14'))
        $project = Join-Path $Output 'divider.ms14'
        [void]$candidate.SaveAs($project)
        if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Multisim did not save the native project.' }
        $app.Disconnect()
        $app.LogFile = Join-Path $Output 'reopen-startup.log'
        $app.Connect()
        if (!$app.IsConnected) { throw 'The fresh Multisim process did not connect.' }
        $circuit = $app.OpenFile($project)
        if ($circuit.FileName -ne $project) { throw 'Multisim did not reopen the saved divider.' }
        $native = $circuit.ReportNetlist($false, 1, '')
        $native | Set-Content -LiteralPath (Join-Path $Output 'native-connections.csv') -Encoding UTF8
        $groups = @($native | ConvertFrom-Csv | Group-Object -Property Net)
        $links = @(foreach ($group in $groups) { ($group.Group.Component | Sort-Object) -join ',' })
        if ($groups.Count -ne 3 -or (($links | Sort-Object) -join ';') -ne 'Ground,R2;R1,R2;R1,VCC') {
            throw 'Multisim did not report the three intended electrical connections.'
        }
        $r1 = [double]$circuit.RLCValue('R1')
        $r2 = [double]$circuit.RLCValue('R2')
        if ($r1 -ne 1000.0 -or $r2 -ne 1000.0) { throw 'The reopened resistances did not match the divider.' }
        $objectPath = Join-Path $Output 'project-objects.json'
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = $ProjectInspector
        $start.Arguments = '--inspect-multisim-divider "' + $project + '" "' + $objectPath + '"'
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $inspector = [Diagnostics.Process]::Start($start)
        try {
            $inspector.WaitForExit()
            if ($inspector.ExitCode -ne 0) { throw 'The native project object readback failed.' }
        } finally {
            $inspector.Dispose()
        }
        $objects = Get-Content -LiteralPath $objectPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $format = [Globalization.CultureInfo]::InvariantCulture
        [IO.File]::WriteAllLines($source, @('* Reconstructed from the reopened Multisim design',
            ('V1 1 0 DC '+([double]$objects.inputVolts).ToString($format)), ('R1 1 2 '+$r1.ToString($format)),
            ('R2 2 0 '+$r2.ToString($format)), '.END'), [Text.Encoding]::ASCII)
        $reopened = $true
    } else {
        [IO.File]::WriteAllLines($source, @('* GhostStage voltage divider', 'V1 1 0 DC 5',
            'R1 1 2 1k', 'R2 2 0 1k', '.END'), [Text.Encoding]::ASCII)
        $circuit = $app.NewFile()
    }
    $commands = Join-Path $Output 'analysis.cir'
    $sourceForEngine = $source
    # XSPICE's source command requires an ASCII path. The project and evidence can use Unicode paths.
    if ($source -match '[^\x20-\x7e]') {
        $temporaryRoots = @([IO.Path]::GetTempPath(), [Environment]::GetFolderPath('CommonDocuments'))
        foreach ($root in $temporaryRoots) {
            if (!$root -or $root -match '[^\x20-\x7e]' -or ![IO.Directory]::Exists($root)) { continue }
            $copy = Join-Path $root ('GhostStage-'+[Guid]::NewGuid().ToString('N')+'.cir')
            try {
                [IO.File]::Copy($source, $copy, $false)
                $temporarySource = $copy
                break
            } catch [UnauthorizedAccessException] { continue }
        }
        if (!$temporarySource) { throw 'NI XSPICE needs a writable ASCII path for its source netlist. Use an ASCII output directory.' }
        $sourceForEngine = $temporarySource
    }
    [IO.File]::WriteAllLines($commands, @('source "' + $sourceForEngine + '"'; 'op'; 'print v(1)'; 'print v(2)'), [Text.Encoding]::ASCII)
    $log = Join-Path $Output 'simulation.log'
    $circuit.DoCommandLine($commands, $log)
    $until = [DateTime]::UtcNow.AddSeconds(20)
    $valuePattern = '(?m)^\s*(-?\d+(?:\.\d+)?[Ee][+-]\d+)\s*$'
    $result = $null
    do {
        Start-Sleep -Milliseconds 150
        if (!(Test-Path -LiteralPath $log)) { continue }
        try { $raw = [IO.File]::ReadAllText($log) } catch [IO.IOException] { continue }
        if ($raw -match '(?m)^Error:' -or $raw -match 'No such vector') { throw 'The Multisim log contains an analysis error.' }
        $sections = [regex]::Split($raw, '(?m)^Command:>print v\([12]\)\s*$')
        if ($sections.Count -ne 3) { continue }
        $inputMatches = [regex]::Matches($sections[1], $valuePattern)
        $outputMatches = [regex]::Matches($sections[2], $valuePattern)
        if (!$inputMatches.Count -or !$outputMatches.Count) { continue }
        $inV = [double]::Parse($inputMatches[0].Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
        $outV = [double]::Parse($outputMatches[0].Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
        $result = @{ inputVolts = $inV; outputVolts = $outV; engine = 'NI Multisim'; version = [string]$app.VersionInfo
            reopened = $reopened; simulationInput = $(if ($reopened) { 'reopened_project_netlist_report' } else { 'sample_netlist' }) }
        if ($reopened) {
            $result.project = $project
            $result.componentCount = $objects.componentCount
            $result.wireCount = $objects.wireCount
        }
        if ([Math]::Abs($inV - 5.0) -gt 0.0001 -or [Math]::Abs($outV - 2.5) -gt 0.0001) {
            throw 'The Multisim voltage divider did not match the expected circuit.'
        }
    } until ($null -ne $result -or [DateTime]::UtcNow -gt $until)
    if ($null -eq $result) { throw 'Multisim did not report both node voltages.' }
    $result | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $Output 'verification.json') -Encoding UTF8
} catch {
    ($_ | Out-String) | Set-Content -LiteralPath (Join-Path $Output 'error.txt') -Encoding UTF8
    exit 1
} finally {
    try {
        if ($null -ne $app -and $app.IsConnected) { $app.Disconnect() }
    } finally {
        if ($temporarySource) { Remove-Item -LiteralPath $temporarySource -ErrorAction SilentlyContinue }
    }
}
