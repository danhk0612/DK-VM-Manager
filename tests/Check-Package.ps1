#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$out = (Resolve-Path -LiteralPath $Folder).Path
function Read-Manifest([string]$Path) { Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable }
$known = @('INSTALL.md','THIRD-PARTY-NOTICES.md','SHA256SUMS.txt')
$noticeFiles = @(Get-ChildItem (Join-Path $root 'notices') -Recurse -File)
if($noticeFiles.Count -ne 11) { throw 'Unexpected notice count' }
foreach($f in $noticeFiles) {
    $name = [IO.Path]::GetRelativePath($root,$f.FullName).Replace('\','/')
    $dest = Join-Path $out $name
    if ($f.Extension -ne '.txt' -or (Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash) {
        throw 'License or notice mismatch'
    }
    $known += $name
}
$lock = (Read-Manifest (Join-Path $root 'src/Cli/packages.lock.json')).dependencies.'net10.0-windows7.0'
$probe = (Read-Manifest (Join-Path $root 'tests/Probe/packages.lock.json')).dependencies.'net10.0-windows7.0'
$packageCount=0
$runtimeCount=0
foreach ($app in 'DK-VM-Manager','cli/dkvm') {
    $known += "$app.exe","$app.deps.json","$app.runtimeconfig.json"
    $prefix = if($app.Contains('/')){'cli/'}else{''}
    $deps = Read-Manifest (Join-Path $out "$app.deps.json")
    if(!$deps.runtimeTarget.name.EndsWith('/win-x64')) { throw 'Unexpected architecture' }
    $frameworks = (Read-Manifest (Join-Path $out "$app.runtimeconfig.json")).runtimeOptions.includedFrameworks
    foreach ($framework in $frameworks) {
        if ($framework.version -ne '10.0.15' -or $framework.name -notin 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App') {
            throw 'Review runtime version and its notices'
        }
        $runtimeCount++
    }
    foreach($item in $deps.libraries.GetEnumerator()) {
        if ($item.Value.type -eq 'package') {
            $id,$version = $item.Key.Split('/')
            if($lock[$id].resolved -ne $version -or $item.Value.sha512 -ne ('sha512-'+$lock[$id].contentHash) -or
               $lock[$id].contentHash -ne $probe[$id].contentHash) { throw 'Unexpected dependency' }
            $packageCount++
        }
    }
    $target=$deps.targets[$deps.runtimeTarget.name]
    foreach($part in $target.Values) {
        foreach($group in 'runtime','native','resources') {
            if(!$part.Contains($group)){ continue }
            foreach($asset in $part[$group].Keys) {
                $leaf=[IO.Path]::GetFileName($asset)
                if($group -eq 'resources'){ $leaf = $part[$group][$asset].locale + '/' + $leaf }
                $known += $prefix+$leaf
            }
        }
    }
}
if($packageCount -ne 5 -or $runtimeCount -ne 3) { throw 'Package inventory changed' }
# WPF satellite resources ship with the Windows Desktop runtime pack outside deps.json.
$packages = (Read-Manifest (Join-Path $root 'src/Desktop/obj/project.assets.json')).packageFolders.Keys | Select-Object -First 1
$desktopPack = Join-Path $packages 'microsoft.windowsdesktop.app.runtime.win-x64/10.0.15/runtimes/win-x64/lib/net10.0'
foreach($satellite in (Get-ChildItem -LiteralPath $desktopPack -Filter '*.resources.dll' -Recurse -File)) {
    $rel = [IO.Path]::GetRelativePath($desktopPack,$satellite.FullName).Replace('\','/')
    $path = Join-Path $out $rel
    if((Test-Path -LiteralPath $path) -and (Get-FileHash -LiteralPath $path).Hash -eq (Get-FileHash -LiteralPath $satellite.FullName).Hash) {
        $known += $rel
    }
}
$files = Get-ChildItem -LiteralPath $out -Force -Recurse -File
foreach($f in $files) {
    $name=[IO.Path]::GetRelativePath($out,$f.FullName).Replace('\','/')
    if ($name -notin $known -or $f.Attributes -band [IO.FileAttributes]::ReparsePoint -or
        $f.Name -match '^(vmrun|vmware|vmtools|vmcli)|credential|\.vm[xs]|\.pfx$|\.png$|\.log$|\.toml$') {
        throw "Unreviewed release file ($($f.Extension))"
    }
}
foreach ($required in 'INSTALL.md','THIRD-PARTY-NOTICES.md','DK-VM-Manager.exe','DK-VM-Manager.dll','cli/dkvm.exe',
    'cli/dkvm.dll','cli/ModelContextProtocol.Core.dll','cli/DK.Vm.Core.dll','DK.Vm.Core.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $out $required) -PathType Leaf)) { throw "Missing $required" }
}
foreach($name in 'DK-VM-Manager','DK.Vm.Core','cli/dkvm','cli/DK.Vm.Core') {
    $bytes=[IO.File]::ReadAllBytes((Join-Path $out "$name.dll"))
    foreach($encoding in [Text.Encoding]::UTF8,[Text.Encoding]::Unicode) {
        $value=$encoding.GetString($bytes)
        if ($value.Contains($env:USERPROFILE,[StringComparison]::OrdinalIgnoreCase) -or
            $value.Contains($root,[StringComparison]::OrdinalIgnoreCase)) { throw 'Private path in program' }
    }
}
"PASS · $($files.Count) files / locked NuGet $packageCount / notices $($noticeFiles.Count) / win-x64"
