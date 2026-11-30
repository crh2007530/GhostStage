param(
    [Parameter(Mandatory)][string] $Zig,
    [Parameter(Mandatory)][string] $DetoursSource,
    [Parameter(Mandatory)][string] $Output
)
$ErrorActionPreference = 'Stop'
$Zig = (Resolve-Path -LiteralPath $Zig).Path
$DetoursSource = (Resolve-Path -LiteralPath $DetoursSource).Path
$Output = [IO.Path]::GetFullPath($Output)
$objectsPath = Join-Path $Output 'obj'
New-Item -ItemType Directory $objectsPath -Force | Out-Null
$flags = @('c++','-target','x86-windows-gnu','-fms-extensions','-DUNICODE','-D_UNICODE',
           '-Wno-macro-redefined', "-I$DetoursSource", '-O2')
$objects = @()
foreach ($name in 'creatwth','detours','modules','disasm','image','disolx86','disolx64','disolia64','disolarm','disolarm64') {
    $object = Join-Path $objectsPath "$name.o"
    & $Zig @flags -c (Join-Path $DetoursSource "$name.cpp") -o $object
    if ($LASTEXITCODE) { throw "Detours compilation failed for $name" }
    $objects += $object
}
& $Zig @flags -shared "$PSScriptRoot/Cursor.cpp" "$PSScriptRoot/Cursor.def" @objects -luser32 -o "$Output/rc-private-cursor32.dll"
if ($LASTEXITCODE) { throw 'Cursor build failed' }
& $Zig @flags -municode "$PSScriptRoot/Launcher.cpp" @objects -luser32 -o "$Output/rc-private-launch.exe"
if ($LASTEXITCODE) { throw 'Launcher build failed' }
Copy-Item -LiteralPath "$PSScriptRoot/worker.py","$PSScriptRoot/recipe.json","$PSScriptRoot/Blank.pdsprj" -Destination $Output -Force
$license = Join-Path (Split-Path $DetoursSource) 'LICENSE.md'
if (Test-Path -LiteralPath $license) { Copy-Item -LiteralPath $license -Destination "$Output/Detours-LICENSE.md" -Force }
