#Requires -Version 5.1
# Static compatibility test. No invocation of VMware, GUI, or credentials.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=Join-Path (Split-Path $PSScriptRoot -Parent) 'src\Core'
$utf8=[Text.UTF8Encoding]::new($false,$true)
$wrapper=[IO.File]::ReadAllText((Join-Path $root 'Bridge.cs'),$utf8)
if (!$wrapper.Contains('CompressionLevel.SmallestSize') -or !$wrapper.Contains('Pack("Bridge.ps1")')) {
    throw 'Verify the bridge resource envelope'
}
foreach($name in 'Bridge.ps1','Guest.ps1','GuestUi.ps1','GuestCleanup.ps1') {
    $source=[IO.File]::ReadAllText((Join-Path $root $name),$utf8)
    $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseInput($source,[ref]$null,[ref]$errors)
    if ($errors.Count -ne 0) {throw "$name parse failed at line $($errors[0].Extent.StartLineNumber)"}
    $definitions=$ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]},$true)
    if ($definitions | Group-Object Name | Where-Object Count -gt 1) {throw 'Duplicate function'}
    if (!$wrapper.Contains('Pack("'+$name+'")')) {throw "Missing fixed resource loader for $name"}
    # Bridge.Pack wraps embedded bytes with GZip. Check the actual transport budget
    # including 500 wrapper characters and 1,200 characters for a normal guest job.
    $bytes=$utf8.GetBytes($source)
    $buffer=[IO.MemoryStream]::new()
    $level=[IO.Compression.CompressionLevel]::Optimal
    $gzip=[IO.Compression.GZipStream]::new($buffer,$level,$true)
    try {$gzip.Write($bytes,0,$bytes.Length)} finally {$gzip.Dispose()}
    $payload=[Convert]::ToBase64String($buffer.ToArray())
    $buffer.Position=0
    $inflate=[IO.Compression.GZipStream]::new($buffer,[IO.Compression.CompressionMode]::Decompress)
    $reader=[IO.StreamReader]::new($inflate,$utf8)
    try {if ($reader.ReadToEnd() -cne $source) { throw "Compression mismatch for $name" }}
    finally { $reader.Dispose() }
    $reserved=if ($name -eq 'Bridge.ps1') {500} else {1700}
    $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes((' '*$reserved)+$payload))
    $budget=if ($name -eq 'Bridge.ps1') {31000} else {15000}
    if ($encoded.Length -gt $budget) {throw "$name exceeds Windows process argument budget"}
    if ($name -eq 'GuestCleanup.ps1') {
        foreach ($guard in @('Test-AppIdle','Confirm-Directory $run','ReparsePoint','$job.reports','$job.sha256',
            '$job.receipt','[IO.File]::Delete($f)','[IO.Directory]::Delete($run,$false)')) {
            if (!$source.Contains($guard)) {throw 'Missing run-folder cleanup guard'}
        }
        if ($source -match 'Remove-Item|-Recurse|::Delete\([^\r\n]*,\s*\$true\)' -or
            $source.IndexOf('Confirm-Directory $run') -gt $source.IndexOf('[IO.File]::Delete')) {
            throw 'Unsafe cleanup order or recursive deletion'
        }
    }
    if ($name -eq 'GuestUi.ps1') {
        $decision = ($definitions | Where-Object Name -eq 'Stop-Input').Extent.Text
        # Only the small exit-code decision may run here. Never execute guest UI code on this machine.
        if ($decision -cnotmatch '\Afunction Stop-Input\(\[int\]\$code\) \{\s*if \(\$attempted\) \{ exit 9 \}\s*exit \$code\s*\}\z') {
            throw 'Unexpected input decision'
        }
        $ps = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' }
        foreach ($flag in '$true', '$false') {
            $test = $decision + [Environment]::NewLine + '$attempted=' + $flag + '; Stop-Input 5'
            $bytes = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($test))
            & (Join-Path $PSHOME $ps) -NoProfile -NonInteractive -EncodedCommand $bytes
            if ($LASTEXITCODE -ne $(if ($flag -eq '$true') {9} else {5})) {throw 'Unexpected input exit code'}
        }
        if ($source -cnotmatch '\$attempted=\$true\s+\$inv\.Invoke\(\)' -or
            $source -cnotmatch '\$attempted=\$true\s+if \(!\[DKUI\]::Put\(' -or
            $source -cnotmatch 'catch \{Stop-Input 1\}') {throw 'Missing partial-input guards'}
    }
    if ($name -eq 'Bridge.ps1') {
        $check=$source.IndexOf('-EncodedCommand $query')
        $busy=$source.IndexOf('if ($powerAction -and $LASTEXITCODE -eq 14)')
        $deny=$source.IndexOf('if ($LASTEXITCODE -ne 0) { Complete-Operation ''SESSION_UNKNOWN'' }')
        if ($check -lt 0 -or $busy -le $check -or $deny -le $busy -or
            !$source.Contains('Test-PowerWindow $powerAction $request.data.autoFrom $request.data.autoUntil') -or
            !$source.Contains('Complete-Operation ''OK'' $observed')) {throw 'Incomplete power dispatch guard'}
        foreach ($required in 'start $vm $mode','stop $vm soft','suspend $vm soft') {
            $call='& $tool @vmArgs '+$required+' 2>$null'
            if (!$source.Contains($call) -or $source.IndexOf($call) -ne $source.LastIndexOf($call)) {
                throw 'Missing or duplicate power command'
            }
            if (!$required.StartsWith('start') -and $source.IndexOf($call) -lt $deny) {
                throw 'Power command must follow the guest activity check'
            }
        }
        if ($source -split '\r?\n' | Where-Object { $_ -match '& \$tool .*?\b(hard|reset|deleteVM|revertToSnapshot)\b' }) {
            throw 'Unsupported power operation'
        }
        $decision=$definitions | Where-Object Name -eq 'Resolve-PowerState'
        if (!$decision -or $decision.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -or
            $n -is [Management.Automation.Language.InvokeMemberExpressionAst]},$true)) {
            throw 'Power decision must be self-contained'
        }
        $resolve=[scriptblock]::Create($decision.Extent.Text+[Environment]::NewLine+'Resolve-PowerState @args')
        foreach ($case in @(
            @('running',0,$true,$false,'TOOLS_READY'),
            @('installed',0,$true,$false,'TOOLS_NOT_READY'),
            @('unknown',0,$true,$true,'TOOLS_NOT_READY'),
            @('unknown',0,$false,$true,'SUSPENDED'),
            @('installed',0,$false,$true,'SUSPENDED'),
            @('unknown',0,$false,$false,'UNCONFIRMED'),
            @('installed',0,$false,$false,'UNCONFIRMED'),
            @('not running',0,$false,$false,'UNCONFIRMED'),
            @('Error: The virtual machine is suspended',1,$false,$false,'SUSPENDED'),
            @('Error: The virtual machine is not powered on',1,$false,$false,'STOPPED'),
            @('unknown',1,$false,$false,'VM_CHECK_FAILED'),
            @('Authentication error',1,$false,$false,'VM_CHECK_FAILED'),
            @('',0,$false,$false,'VM_CHECK_FAILED')
        )) {
            if ((& $resolve $case[0] $case[1] $case[2] $case[3]) -cne $case[4]) {throw "Power observation failed for $($case[4])"}
        }
        $activity=$definitions | Where-Object Name -eq 'Resolve-VmActivity'
        if (!$activity -or $activity.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -or
            $n -is [Management.Automation.Language.InvokeMemberExpressionAst]},$true)) {throw 'Invalid VM activity check'}
        $inventory=[scriptblock]::Create($activity.Extent.Text+[Environment]::NewLine+'Resolve-VmActivity @args')
        $vm='D:\Demo\Win11.vmx'
        $empty=@('Total running VMs: 0')
        $one=@('Total running VMs: 1',$vm)
        $other=@('Total running VMs: 1','D:\Demo\Other.vmx')
        if ((& $inventory $vm $empty 0 $false) -ne 'IDLE' -or
            (& $inventory $vm $one 0 $false) -ne 'ACTIVE' -or
            (& $inventory $vm $other 0 $false) -ne 'IDLE' -or
            (& $inventory $vm $empty 0 $true) -ne 'ACTIVE' -or
            (& $inventory $vm $empty 1 $false) -ne 'UNKNOWN' -or
            (& $inventory $vm @('Total running VMs: 1') 0 $false) -ne 'UNKNOWN' -or
            (& $inventory $vm @('Total running VMs: 1','?') 0 $false) -ne 'UNKNOWN' -or
            (& $inventory $vm @('') 0 $false) -ne 'UNKNOWN') {throw 'Unreliable VMware inventory'}
        # Workstation 17.5 can retain a VMX tab lock and report installed after either stop or suspend.
        if (!$source.Contains('$activity = Resolve-VmActivity') -or $source.Contains('Get-Process vmware-vmx') -or
            !$source.Contains('$locked = $activity -eq ''ACTIVE''') -or
            !$source.Contains('if ($activity -eq ''UNKNOWN'') { Complete-Operation ''VM_CHECK_FAILED'' }')) {
            throw 'A VMX tab lock and a host-wide worker cannot establish target VM activity'
        }
        foreach ($case in @(
            @($empty,$false,$true,'SUSPENDED'),
            @($empty,$false,$false,'UNCONFIRMED'),
            @($other,$false,$false,'UNCONFIRMED'),
            @($one,$false,$false,'TOOLS_NOT_READY'),
            @($empty,$true,$false,'TOOLS_NOT_READY'),
            @($other,$true,$true,'TOOLS_NOT_READY')
        )) {
            $active=(& $inventory $vm $case[0] 0 $case[1]) -eq 'ACTIVE'
            if ((& $resolve 'installed' 0 $active $case[2]) -ne $case[3]) {throw "Stale VMX lock case failed: $($case[3])"}
        }
        $diskOnly=$source.IndexOf('$inventory -notcontains $vm) { Complete-Operation $observed }')
        $running=$source.IndexOf('Complete-Operation $observed ''running''')
        if ($diskOnly -lt 0 -or $running -le $diskOnly) {throw 'Disk lock alone cannot prove a running VM'}
        $mode=$definitions | Where-Object Name -eq 'Get-StartMode'
        $gate=$source.IndexOf('if ($mode -notin ''gui'',''nogui'') { Complete-Operation $mode }')
        if (!$mode -or $gate -lt 0 -or $source.IndexOf('start $vm $mode') -le $gate -or
            !$source.Contains('Get-StartMode $tool $request.data.background $request.data.existingWorkstation')) {
            throw 'Missing Workstation start guard'
        }
        # Exercise only the mode selector. No real processes, signatures or VM operations.
        & {
            function Get-Process { $scriptWindows }
            function Get-AuthenticodeSignature { $signature }
            . ([scriptblock]::Create($mode.Extent.Text))
            $path='D:\Demo\vmrun.exe'
            $scriptWindows=@()
            if ((Get-StartMode $path $true $false) -ne 'nogui' -or (Get-StartMode $path $false $false) -ne 'gui' -or
                (Get-StartMode $path $true $true) -ne 'WORKSTATION_REQUIRED') {throw 'Unexpected start without UI'}
            $window=[pscustomobject]@{SessionId=[Diagnostics.Process]::GetCurrentProcess().SessionId
                MainWindowHandle=1; Responding=$true; Path='D:\Demo\vmware.exe'}
            $scriptWindows=@($window)
            $cert=[pscustomobject]@{}
            $cert | Add-Member ScriptMethod GetNameInfo { 'VMware, Inc.' }
            $signature=[pscustomobject]@{Status='Valid'; SignerCertificate=$cert}
            if ((Get-StartMode $path $true $true) -ne 'gui') {throw 'MCP must use Workstation'}
            $signature.Status='UnknownError'
            if ((Get-StartMode $path $false $true) -ne 'TOOL_UNTRUSTED') {throw 'Untrusted Workstation'}
            $scriptWindows=@($window,$window)
            if ((Get-StartMode $path $true $true) -ne 'WORKSTATION_REQUIRED') {throw 'Ambiguous Workstation'}
            $scriptWindows=@($window)
            $window.SessionId++
            if ((Get-StartMode $path $true $true) -ne 'WORKSTATION_REQUIRED') {throw 'Wrong Workstation session'}
        }
        $fallback=$definitions | Where-Object Name -eq 'Test-InstalledProbe'
        if (!$fallback -or $fallback.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -or
            $n -is [Management.Automation.Language.InvokeMemberExpressionAst]},$true)) {throw 'Invalid installed-state decision'}
        $testProbe=[scriptblock]::Create($fallback.Extent.Text+[Environment]::NewLine+'Test-InstalledProbe @args')
        foreach ($op in 'check','tools','observe','power','ui','collect','screenshot','deploy','launch','cleanup') {
            if ((& $testProbe $op $true @('installed') 0) -ne ($op -eq 'check')) {throw 'Unexpected credentialed check'}
        }
        if ((& $testProbe 'check' $false @('installed') 0) -or (& $testProbe 'check' $true @('installed') 1) -or
            (& $testProbe 'check' $true @('unknown') 0) -or (& $testProbe 'check' $true @('installed','running') 0)) {
            throw 'Invalid tools diagnostic allowed'
        }
        $live=$source.IndexOf('Resolve-VmActivity $vm $inventory $LASTEXITCODE $false')
        $read=$source.IndexOf('listProcessesInGuest $vm')
        $confirm=$source.IndexOf('$again -notcontains ''running''')
        $guest=$source.IndexOf('runProgramInGuest $vm')
        if ($live -lt 0 -or $read -le $live -or $confirm -le $read -or $guest -le $confirm -or
            $source.LastIndexOf('listProcessesInGuest $vm') -ne $read) {throw 'Installed-state guard order'}
        $bounds=$definitions | Where-Object Name -eq 'Test-PowerWindow'
        if (!$bounds -or $bounds.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -or
            $n -is [Management.Automation.Language.InvokeMemberExpressionAst]},$true)) {throw 'Invalid power window decision'}
        $validate=[scriptblock]::Create($bounds.Extent.Text+[Environment]::NewLine+'Test-PowerWindow @args')
        foreach ($case in @(
            @('suspend',0,0,$true), @('stop',0,0,$true), @('stop',1,1,$true),
            @('stop',630000000000000001L,630000000000000045L,$true),
            @('suspend',1,2,$false), @('stop',2,1,$false), @('stop',0,1,$false),
            @('stop',1,0,$false), @('stop',-1,1,$false), @('stop',1,[long]::MaxValue,$false),
            @('stop','0',0,$false), @('stop',$null,$null,$false), @('reset',0,0,$false)
        )) {
            if ((& $validate $case[0] $case[1] $case[2]) -ne $case[3]) {throw 'Unsafe power window decision'}
        }
        if (!$source.Contains("if (`$step -eq 'ui' -and `$LASTEXITCODE -eq 9) { Complete-Operation 'INPUT_UNCERTAIN' }")) {
            throw 'Missing partial-input error mapping'
        }
        $lines=[regex]::Split($source,'\r?\n')
        $calls=0
        for ($i=0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('& $tool ')) {
                if (!$i -or $lines[$i-1].Trim() -ne 'Assert-VmIdle') {throw 'Missing external-use guard'}
                $calls++
            }
        }
        if ($calls -lt 11) {throw 'Unexpected VMware operation coverage'}
        $node=$ast.Find({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$probe'},$true)
        if (!$node) {throw 'Missing probe'}
        $probe=$node.Right.Expression.Value
        foreach ($guard in 'Win32_OperatingSystem -Property LastBootUpTime','StartTime.ToUniversalTime().Ticks',
            'Win32_ComputerSystem -Property UserName','SessionId -notin 0,$s','[ConsoleTest]::IdleWindows()',
            '$workRoot="$env:LOCALAPPDATA\CodexVM\"','$proc.Path.StartsWith($workRoot','[ConsoleTest]::IsNormal()',
            'Test-StartupEpoch $powerWindow.autoFrom $powerWindow.autoUntil $boot $login') {
            if (!$probe.Contains($guard)) {throw "Missing guest power guard $guard"}
        }
        if ($probe -match 'CommandLine|MainWindowTitle|GetWindowText|Write-Host|Write-Output') {throw 'Guest data disclosure'}
        $sample=@{autoFrom=630000000000000001L;autoUntil=[DateTime]::MaxValue.Ticks} | ConvertTo-Json -Compress
        $packed=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($sample))
        $roundtrip=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($packed)) | ConvertFrom-Json
        if ($roundtrip.autoFrom -ne 630000000000000001L -or $roundtrip.autoUntil -ne [DateTime]::MaxValue.Ticks) {throw 'Tick precision lost'}
        $guarded='$ErrorActionPreference="Stop";$powerWindow=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("' + $packed + '")) | ConvertFrom-Json;if (!$powerWindow) {exit 14};' + $probe
        $length=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($guarded)).Length
        if ($length -gt 15000) {throw "Power probe length $length exceeds the guest argument budget"}
        $parsed=[Management.Automation.Language.Parser]::ParseInput($guarded,[ref]$null,[ref]$errors)
        if ($errors.Count -ne 0) {throw 'Invalid session probe'}
        $epoch=$parsed.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Test-StartupEpoch'},$true)
        if (!$epoch -or $epoch.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -or
            $n -is [Management.Automation.Language.InvokeMemberExpressionAst]},$true)) {throw 'Invalid boot time check'}
        $validEpoch=[scriptblock]::Create($epoch.Extent.Text+[Environment]::NewLine+'Test-StartupEpoch @args')
        foreach ($case in @(@(10,20,$true),@(13,19,$true),@(9,15,$false),@(12,21,$false),@(17,14,$false),@(0,0,$false))) {
            if ((& $validEpoch 10 20 $case[0] $case[1]) -ne $case[2]) {throw 'Invalid boot/login window'}
        }
        "PASS power / bounded automatic stop / guarded guest probe length $length"
    }
    "PASS $name / PowerShell $($PSVersionTable.PSVersion) / encoded length $($encoded.Length)"
}
