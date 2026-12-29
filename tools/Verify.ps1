#Requires -Version 7.0
[CmdletBinding()]
param([switch]$Legacy, [switch]$Snapshots, [switch]$Package, [string]$Name)
$ErrorActionPreference = 'Stop'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Set-StrictMode -Version Latest
function Invoke-DotnetStep {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet step failed ($LASTEXITCODE)" }
}
function Invoke-LocalChecks([string]$program) {
    & $program --help | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'CLI help failed' }
    $response = & $program --probe --json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or !$response.ok -or $response.evidence.called -ne 'vm_list') { throw 'MCP probe failed' }
    Invoke-DotnetStep run --project tests/Probe -c Release --no-build -- --cli $program
}
Push-Location -LiteralPath (Split-Path $PSScriptRoot -Parent)
try {
    if ($Snapshots -and !$Legacy) { throw 'Use -Legacy with -Snapshots' }
    if ($Legacy -and (Get-Process vmrun -ErrorAction SilentlyContinue)) { throw 'VMware operation already in progress' }
    Invoke-DotnetStep restore DK-VM-Manager.slnx --locked-mode --source https://api.nuget.org/v3/index.json
    Invoke-DotnetStep build DK-VM-Manager.slnx -c Release --no-restore -warnaserror
    & ./tests/Check-Ui.ps1
    & ./tests/Check-Bridge.ps1
    & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -File ./tests/Check-Bridge.ps1
    if ($LASTEXITCODE -ne 0) { throw 'Windows PowerShell compatibility check failed' }
    $cli = (Resolve-Path src/Cli/bin/Release/net10.0-windows/dkvm.exe).Path
    $options = @('--cli',$cli)
    if ($Legacy) { $options += @('--legacy','--tools') }
    if ($Snapshots) { $options += '--snapshots' }
    Invoke-DotnetStep run --project tests/Checks -c Release --no-build -- @options
    Invoke-DotnetStep run --project tests/Probe -c Release --no-build
    Invoke-LocalChecks $cli
    if (!$Package) { return }
    if (!$Name) { $Name = "DK-VM-Manager-win-x64-" + (Get-Date -Format 'yyyyMMdd-HHmmss') }
    if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,80}$' -or $Name.EndsWith('.')) { throw 'Invalid output name' }
    $base = Join-Path $PWD 'artifacts'
    if ((Test-Path -LiteralPath $base) -and ((Get-Item -LiteralPath $base).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Linked output folder' }
    $out = Join-Path $base $Name
    if ((Test-Path -LiteralPath $out) -or (Test-Path -LiteralPath "$out.zip")) { throw 'Output already exists' }
    New-Item -ItemType Directory -Path $out | Out-Null
    Invoke-DotnetStep publish src/Desktop -c Release --no-restore -r win-x64 --self-contained true -o $out
    Invoke-DotnetStep publish src/Cli -c Release --no-restore -r win-x64 --self-contained true -o "$out/cli"
    Copy-Item -LiteralPath INSTALL.md,THIRD-PARTY-NOTICES.md -Destination $out
    Copy-Item -LiteralPath notices -Destination $out -Recurse
    & ./tests/Check-Package.ps1 -Folder $out
    Invoke-LocalChecks "$out/cli/dkvm.exe"
    $lines = foreach ($f in (Get-ChildItem -LiteralPath $out -File -Recurse | Sort-Object FullName)) {
        $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash
        "$hash  $([IO.Path]::GetRelativePath($out,$f.FullName).Replace('\','/'))"
    }
    [IO.File]::WriteAllLines((Join-Path $out 'SHA256SUMS.txt'),[string[]]$lines,[Text.UTF8Encoding]::new($false))
    [IO.Compression.ZipFile]::CreateFromDirectory($out,"$out.zip",[IO.Compression.CompressionLevel]::Optimal,$true)
    $archive=[IO.Compression.ZipFile]::OpenRead("$out.zip")
    try {
        $expected=@{}
        foreach($line in $lines){ $expected[$line.Substring(66)]=$line.Substring(0,64) }
        $expected['SHA256SUMS.txt']=(Get-FileHash -LiteralPath "$out/SHA256SUMS.txt").Hash
        foreach($entry in $archive.Entries) {
            if (!$entry.FullName.StartsWith("$Name/")) { throw 'Invalid ZIP root' }
            $path=$entry.FullName.Substring($Name.Length+1)
            $stream=$entry.Open()
            try { $actual=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if($expected[$path] -ne $actual){throw 'Archive mismatch'}
            $expected.Remove($path)
        }
        if($expected.Count){throw 'Incomplete archive'}
        "PASS $Name.zip ($($archive.Entries.Count) files)"
    } finally { $archive.Dispose() }
} finally { Pop-Location }
