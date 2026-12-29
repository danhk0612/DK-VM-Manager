# Guest only. All validation finishes before any file is removed.
$ErrorActionPreference='Stop'
function Test-AppIdle {
    if ($prior.stage -eq 'requested' -and (Get-Process -Id $prior.pid -ErrorAction SilentlyContinue)) {exit 14}
    if (Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($run+'\',[StringComparison]::OrdinalIgnoreCase) }) {exit 14}
}
function Assert-Plain([string]$path) {
    if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) {exit 15}
}
function Get-Digest([IO.Stream]$stream) {
    try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
    finally { $stream.Dispose() }
}
function Confirm-Directory([string]$path) {
    foreach ($item in [IO.Directory]::EnumerateFileSystemEntries($path)) {
        Assert-Plain $item
        if ([IO.Directory]::Exists($item)) {
            if (!$dirs.ContainsKey($item)) {exit 15}
            Confirm-Directory $item
        } else {
            if (!$files.ContainsKey($item)) {exit 15}
            if (Get-Item -LiteralPath $item -Force -Stream * | Where-Object Stream -ne ':$DATA') {exit 15}
            $stream = [IO.File]::Open($item,'Open','Read','Read')
            $open.Add($item,$stream)
            if ([BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') -cne $files[$item]) {exit 15}
        }
    }
}
$open=@{}
$sha=[Security.Cryptography.SHA256]::Create()
try {
    $session=(Get-Process -Id $PID).SessionId
    if ($stage -cne 'cleanup' -or !$session -or !(Get-Process explorer | Where-Object SessionId -eq $session) -or
        (Get-Process LogonUI,consent -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {exit 2}
    if ((Get-CimInstance Win32_ComputerSystem).Manufacturer -ne 'VMware, Inc.') {exit 2}
    $run=$job.run
    if ([IO.Path]::GetFullPath($run) -cne $run -or [IO.Path]::GetDirectoryName($run) -ne "$env:LOCALAPPDATA\CodexVM\Apps" -or
        [IO.Path]::GetFileName($run) -cnotmatch '\Adk-[a-f0-9]{32}\z') {exit 15}
    for ($parent=$run; $parent; $parent=[IO.Path]::GetDirectoryName($parent)) { Assert-Plain $parent }
    $root="$run\payload"
    $zip="$run\payload.zip"
    $receipt="$run\result.json"
    foreach ($p in $root,$zip,$receipt) { Assert-Plain $p }
    if ((Get-Item -LiteralPath $receipt).Length -gt 4096) {exit 15}
    $prior=[IO.File]::ReadAllText($receipt) | ConvertFrom-Json
    if ($prior.stage -cnotin 'deployed','requested' -or $prior.runId -cne [IO.Path]::GetFileName($run).Substring(3) -or
        $prior.sha256 -cne $job.sha256 -or $prior.count -ne $job.count -or $job.count -lt 1 -or $job.count -gt 10000) {exit 15}
    Test-AppIdle
    $files=@{}
    $dirs=@{}
    $dirs.Add($root,$true)
    $files.Add($receipt,$job.receipt)
    $files.Add($zip,$job.sha256)
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -cne $job.sha256) {exit 15}
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive=[IO.Compression.ZipFile]::OpenRead($zip)
    try {
        if ($archive.Entries.Count -ne $job.count) {exit 15}
        foreach ($entry in $archive.Entries) {
            $path=[IO.Path]::GetFullPath([IO.Path]::Combine($root,$entry.FullName))
            if (!$path.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)) {exit 15}
            $files.Add($path,(Get-Digest $entry.Open()))
            for ($dir=[IO.Path]::GetDirectoryName($path); $dir -ne $root; $dir=[IO.Path]::GetDirectoryName($dir)) {
                $dirs[$dir]=$true
            }
        }
    } finally { $archive.Dispose() }
    $reports=[Collections.Generic.List[string]]::new()
    foreach ($file in [IO.Directory]::EnumerateFiles($run,'ui-*.json')) {
        Assert-Plain $file
        if ([IO.Path]::GetFileName($file) -cnotmatch '\Aui-([a-f0-9]{32})\.json\z' -or
            (Get-Item -LiteralPath $file).Length -gt 65536) {exit 15}
        $digest=Get-Digest ([IO.File]::OpenRead($file))
        $reports.Add($Matches[1]+$digest)
        $files.Add($file,$digest)
    }
    $reports.Sort([StringComparer]::Ordinal)
    $bytes=[Text.Encoding]::ASCII.GetBytes(($reports -join ''))
    if ([BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','') -cne $job.reports) {exit 15}
    Confirm-Directory $run
    if ($open.Count -ne $files.Count) {exit 15}
    Test-AppIdle
    # Do not recursively delete a folder. A late, unknown file must survive.
    foreach ($f in $open.Keys) {
        $open[$f].Dispose()
        [IO.File]::Delete($f)
    }
    foreach ($dir in ($dirs.Keys | Sort-Object Length -Descending)) { [IO.Directory]::Delete($dir,$false) }
    [IO.Directory]::Delete($run,$false)
    if (Test-Path -LiteralPath $run) {exit 1}
    exit 0
} catch {exit 15}
finally {
    foreach ($stream in $open.Values) { $stream.Dispose() }
    $sha.Dispose()
}
