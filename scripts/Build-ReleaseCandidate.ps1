param([Parameter(Mandatory)][string]$OutputRoot)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$out = [IO.Path]::GetFullPath($OutputRoot)
if (Test-Path -LiteralPath $out) { throw 'Choose an unused output directory.' }
$payload = Join-Path $out 'payload'
[void](New-Item -ItemType Directory -Path $payload)
$publish = @('publish',(Join-Path $repo 'GhostStage.csproj'),'-c','Release','-r','win-x64','--self-contained','true',
    '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:DebugType=None','-o',$payload)
& dotnet @publish
if ($LASTEXITCODE -ne 0) { throw 'GhostStage publish failed.' }
$required = @('GhostStage.exe','THIRD-PARTY-NOTICES.txt','adapters/multisim/divider-template.ms14')
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $name) -PathType Leaf)) { throw "Package contents missing $name" }
}
$documents = @((Join-Path $repo 'LICENSE'),(Join-Path $repo 'docs/MULTISIM_RELEASE.md'),(Join-Path $PSScriptRoot 'Verify-MultisimPackage.ps1'))
Copy-Item -LiteralPath $documents -Destination $payload
$archive = Join-Path $out 'GhostStage-win-x64.zip'
Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $archive -CompressionLevel Optimal
$digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
("$digest  " + [IO.Path]::GetFileName($archive)) | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Write-Output $archive
