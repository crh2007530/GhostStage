param([int]$AppPid, [string]$Output, [switch]$CompileOnly, [string]$InstallDirectory, [string]$PartTemplate)
$ErrorActionPreference = 'Stop'
if (!$InstallDirectory) {
    $classId = (Get-Item -LiteralPath 'Registry::HKEY_CLASSES_ROOT\SldWorks.Application\CLSID').GetValue('')
    $server = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\CLSID\$classId\LocalServer32").GetValue('')
    if ($server -notmatch '^"?(.+?\.exe)(?:"|\s|$)') { throw 'Unable to resolve the registered SOLIDWORKS executable.' }
    $InstallDirectory = Split-Path -LiteralPath $Matches[1]
}
$library = Join-Path (Resolve-Path -LiteralPath $InstallDirectory).Path 'SolidWorks.Interop.sldworks.dll'
$template = if ($PartTemplate) { $PartTemplate } else { Join-Path $env:ProgramData 'SOLIDWORKS/SOLIDWORKS 2025/templates/gb_part.prtdot' }
try {
    $workflow = Join-Path $PSScriptRoot 'bin/SolidWorksSketch.dll'
    if ($CompileOnly) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $workflow) -Force | Out-Null
        $pending = Join-Path (Split-Path -Parent $workflow) ('SolidWorksSketch-' + [guid]::NewGuid().ToString('N') + '.dll')
        Add-Type -Path (Join-Path $PSScriptRoot 'SolidWorksSketch.cs') -ReferencedAssemblies 'System.dll','System.Core.dll',$library -OutputAssembly $pending
        Move-Item -LiteralPath $pending -Destination $workflow -Force
        'Native CAD workflow compiled against the installed SOLIDWORKS interface.'
        return
    }
    if ($AppPid -le 0 -or !(Test-Path -LiteralPath $Output -PathType Container) -or !(Test-Path -LiteralPath $template -PathType Leaf)) {
        throw 'An isolated SOLIDWORKS PID, an existing output directory, and an existing part template are required.'
    }
    [void][Reflection.Assembly]::LoadFrom($library)
    [void][Reflection.Assembly]::LoadFrom($workflow)
    $result = [SolidWorksSketch]::Run($AppPid, $template, $Output)
    @{ok=$true; proof=$result} | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $Output 'solidworks-proof.json') -Encoding UTF8
} catch {
    if (!$CompileOnly) { @{ok=$false; error=$_.Exception.ToString()} | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $Output 'solidworks-proof.json') -Encoding UTF8 }
    throw
}
