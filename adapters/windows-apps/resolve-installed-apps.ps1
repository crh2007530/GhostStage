param([string]$Output)

$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class GhostStageShortcutTarget {
    [DllImport("msi.dll", EntryPoint="MsiGetShortcutTargetW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint GetTarget(string shortcut, StringBuilder product, StringBuilder feature, StringBuilder component);
    [DllImport("msi.dll", EntryPoint="MsiGetComponentPathW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern int GetPath(string product, string component, StringBuilder path, ref uint size);

    public static string GetInstalledExecutable(string shortcut) {
        var product = new StringBuilder(39);
        var feature = new StringBuilder(256);
        var component = new StringBuilder(39);
        if (GetTarget(shortcut, product, feature, component) != 0) return null;
        var path = new StringBuilder(32768);
        uint size = (uint)path.Capacity;
        if (GetPath(product.ToString(), component.ToString(), path, ref size) != 3) return "";
        return path.ToString();
    }
}
'@
$startApps = @(Get-StartApps)
$names = @{}
foreach ($app in $startApps) { $names[$app.AppID] = $app.Name }
$packaged = foreach ($package in (Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage })) {
    try { $manifest = Get-AppxPackageManifest -Package $package.PackageFullName }
    catch {
        [pscustomobject]@{name=$package.Name; source='appx-manifest'; appId=$package.PackageFamilyName; path=$null;
            availability='manifest_unavailable'; version=[string]$package.Version}
        continue
    }
    foreach ($application in $manifest.SelectNodes("/*[local-name()='Package']/*[local-name()='Applications']/*[local-name()='Application']")) {
        $id = $package.PackageFamilyName + '!' + $application.GetAttribute('Id')
        $name = if ($names.ContainsKey($id)) {$names[$id]} else {$package.Name}
        $target = $application.GetAttribute('Executable')
        $path = $null
        $state = 'activation_only'
        if ($target -and $package.InstallLocation -and -not [IO.Path]::IsPathRooted($target) -and $target -notmatch '[%$]') {
            try {
                $base = [IO.Path]::GetFullPath($package.InstallLocation).TrimEnd('\') + '\'
                $candidate = [IO.Path]::GetFullPath((Join-Path $base $target))
                if ($candidate.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) {
                    $path = $candidate
                    $state = if ([IO.File]::Exists($path)) {'file_resolved'} else {'registered_file_unavailable'}
                }
            } catch { $state = 'invalid_manifest_path' }
        }
        [pscustomobject]@{name=$name; source='appx-manifest'; appId=$id; path=$path; availability=$state; version=[string]$package.Version}
    }
}

$shell = New-Object -ComObject WScript.Shell
$shortcuts = foreach ($folder in 'Programs','CommonPrograms','DesktopDirectory','CommonDesktopDirectory') {
    $directory = [Environment]::GetFolderPath($folder)
    if (-not $directory) { continue }
    $source = if ($folder -like '*Desktop*') {'desktop-launcher'} else {'start-menu-launcher'}
    $links = if ($folder -like '*Desktop*') {
        Get-ChildItem -LiteralPath $directory -Filter '*.lnk' -File -ErrorAction SilentlyContinue
    } else {
        Get-ChildItem -LiteralPath $directory -Filter '*.lnk' -File -Recurse -ErrorAction SilentlyContinue
    }
    foreach ($link in $links) {
        $msi = $null
        try {
            $msi = [GhostStageShortcutTarget]::GetInstalledExecutable($link.FullName)
            $target = if ($null -ne $msi) {$msi} else {
                [Environment]::ExpandEnvironmentVariables($shell.CreateShortcut($link.FullName).TargetPath)
            }
        } catch { $target = '' }
        $state = if (!$target -and $null -ne $msi) {'msi_component_unavailable'} elseif (!$target) {'activation_only'} elseif ([IO.File]::Exists($target)) {'file_resolved'} else {'registered_file_unavailable'}
        [pscustomobject]@{name=$link.BaseName; source=$source; launcher=$link.FullName; path=$target; availability=$state}
    }
}
$json = @{startMenu=$startApps; packaged=@($packaged); shortcuts=@($shortcuts)} | ConvertTo-Json -Depth 6 -Compress
if ($Output) { $json | Set-Content -LiteralPath $Output -Encoding UTF8 }
else {
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    [Console]::WriteLine($json)
}
