# Runs only inside a verified interactive guest. Parameters are data, not source text.
$ErrorActionPreference = 'Stop'
try {
    $session = (Get-Process -Id $PID).SessionId
    if ($session -eq 0 -or !(Get-Process explorer | Where-Object SessionId -eq $session)) { exit 2 }
    if (Get-Process LogonUI,consent -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session) { exit 2 }
    function Test-PlainPath([string]$path) {
        while ($path) {
            if ((Test-Path -LiteralPath $path) -and ((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'link' }
            $path = [IO.Path]::GetDirectoryName($path)
        }
    }
    $run = $job.run
    if ([IO.Path]::GetFullPath($run) -ne $run -or
        [IO.Path]::GetFileName($run) -notmatch '\Adk-[a-f0-9]{32}\z' -or
        [IO.Path]::GetFileName([IO.Path]::GetDirectoryName($run)) -ne 'Apps') {exit 3}
    Test-PlainPath $run
    $target = Join-Path $run 'payload'
    $zip = Join-Path $run 'payload.zip'
    $receipt = Join-Path $run 'result.json'
    $runId = [IO.Path]::GetFileName($run).Substring(3)
    if ($stage -eq 'prepare') {
        if (Test-Path -LiteralPath $run) { exit 3 }
        New-Item -ItemType Directory -Path $run -ErrorAction Stop | Out-Null
        exit 0
    }
    if (!(Test-Path -LiteralPath $run -PathType Container)) { exit 4 }
    foreach ($path in @($target,$zip,$receipt)) { Test-PlainPath $path }
    if ($stage -eq 'expand') {
        $actualHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
        if ($actualHash -ne $job.sha256) { exit 5 }
        if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath $receipt)) { exit 6 }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            if ($archive.Entries.Count -ne $job.count) { exit 7 }
            foreach ($item in $archive.Entries) {
                $full = [IO.Path]::GetFullPath([IO.Path]::Combine($target, $item.FullName))
                if (!$full.StartsWith(($target+'\'),[StringComparison]::OrdinalIgnoreCase)) { exit 8 }
            }
        } finally { $archive.Dispose() }
        Expand-Archive -LiteralPath $zip -DestinationPath $target
        $fileCount = @(Get-ChildItem -LiteralPath $target -Recurse -File -Force).Count
        if ($fileCount -ne $job.count) { exit 9 }
        $evidence = @{stage='deployed';count=$fileCount;sha256=$actualHash;runId=$runId}
        $evidence | ConvertTo-Json -Compress | Set-Content -LiteralPath $receipt -Encoding UTF8
    } elseif ($stage -eq 'launch') {
        $file = [IO.Path]::GetFullPath([IO.Path]::Combine($target,$job.app))
        if (!$file.StartsWith(($target+'\'),[StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetExtension($file) -ne '.exe') { exit 10 }
        Test-PlainPath $file
        $prior = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($prior.stage -ne 'deployed') { exit 11 }
        @{stage='requesting'} | ConvertTo-Json -Compress | Set-Content -LiteralPath $receipt -Encoding UTF8
        $child = Start-Process -FilePath $file -WorkingDirectory ([IO.Path]::GetDirectoryName($file)) -PassThru
        @{stage='requested';pid=$child.Id;count=$prior.count;sha256=$prior.sha256;runId=$runId} | ConvertTo-Json -Compress | Set-Content -LiteralPath $receipt -Encoding UTF8
    } elseif ($stage -eq 'collect') {
        if ((Get-Item -LiteralPath $receipt).Length -gt 4096) { exit 12 }
    } else { exit 13 }
    exit 0
} catch { exit 1 }
