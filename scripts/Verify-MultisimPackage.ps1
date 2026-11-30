param([Parameter(Mandatory)][string]$EvidenceDirectory)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'GhostStage.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Run this from the extracted GhostStage package.' }
$evidence = [IO.Path]::GetFullPath($EvidenceDirectory)
if (Test-Path -LiteralPath $evidence) { throw 'Choose an unused evidence directory.' }
$launch = @{FilePath=$exe; ArgumentList=@('--verify-multisim-package', ('"' + $evidence + '"'))
    WorkingDirectory=$PSScriptRoot; WindowStyle='Hidden'; PassThru=$true; Wait=$true}
$run = Start-Process @launch
$reportPath = Join-Path $evidence 'acceptance.json'
if (!(Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw "Missing acceptance report (exit $($run.ExitCode))." }
$report = Get-Content -LiteralPath $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($run.ExitCode -ne 0 -or !$report.accepted -or $report.executableSha256 -ne (Get-FileHash -LiteralPath $exe).Hash) {
    throw "Multisim package acceptance failed. See $reportPath"
}
Write-Output $reportPath
