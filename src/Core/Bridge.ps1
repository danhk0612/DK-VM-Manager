# Windows PowerShell 5.1 child, embedded in Core. Only a fixed operation is accepted.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
function Complete-Operation([string]$Code, [string]$Info = '') {
    [Console]::WriteLine((@{code=$Code;info=$Info} | ConvertTo-Json -Compress))
    exit 0
}
function Read-ProtectedValue([string]$Text) {
    $b = [Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($Text), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try { [Text.Encoding]::Unicode.GetString($b) } finally { [array]::Clear($b,0,$b.Length) }
}
function Assert-VmIdle {
    if (Get-Process vmrun -ErrorAction SilentlyContinue) { Complete-Operation 'BUSY' }
}
function Resolve-PowerState([string[]]$lines, [int]$status, [bool]$locked, [bool]$suspended) {
    if ($status -eq 0 -and $lines -contains 'running') { return 'TOOLS_READY' }
    if (!$locked -and $lines -match 'virtual machine is suspended') { return 'SUSPENDED' }
    # Never infer a shutdown from an empty inventory, a failed password, or an unknown error.
    $off = $lines -match 'virtual machine is not powered on|virtual machine is powered off'
    if (!$off -and ($status -ne 0 -or !($lines -match '^(unknown|installed|not running|not installed)$'))) {
        return 'VM_CHECK_FAILED'
    }
    if ($locked) { return 'TOOLS_NOT_READY' }
    if ($suspended) { return 'SUSPENDED' }
    if (!$off) { return 'UNCONFIRMED' }
    return 'STOPPED'
}
function Resolve-VmActivity([string]$vm,[string[]]$inventory,[int]$status,[bool]$diskLocked) {
    # Workstation's open tab can keep the .vmx.lck after a soft stop or suspend.
    if ($diskLocked) { return 'ACTIVE' }
    if ($status -ne 0 -or !$inventory.Count -or $inventory[0] -notmatch ':\s*(\d{1,6})\s*$' -or
        [int]$Matches[1] -ne $inventory.Count - 1) { return 'UNKNOWN' }
    for ($i=1; $i -lt $inventory.Count; $i++) {
        if ($inventory[$i] -eq $vm) { return 'ACTIVE' }
        if ($inventory[$i] -notmatch '^[A-Za-z]:\\.+\.vmx\z') { return 'UNKNOWN' }
    }
    return 'IDLE'
}
function Get-StartMode([string]$tool,[bool]$background,[bool]$existingWorkstation) {
    if (!$existingWorkstation) {
        if ($background) { return 'nogui' }
        return 'gui'
    }
    # A VMX launched inside the MCP process tree can die when the client disconnects.
    $path = [IO.Path]::Combine([IO.Path]::GetDirectoryName($tool),'vmware.exe')
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $windows = @(Get-Process -Name vmware -ErrorAction SilentlyContinue | Where-Object {
        $_.SessionId -eq $session -and $_.MainWindowHandle -ne 0 -and $_.Responding -and $_.Path -eq $path
    })
    if ($windows.Count -ne 1) { return 'WORKSTATION_REQUIRED' }
    $sig = Get-AuthenticodeSignature -LiteralPath $path
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName',$false) -notin @('VMware, Inc.','Broadcom Inc.')) {
        return 'TOOL_UNTRUSTED'
    }
    return 'gui'
}
function Test-PowerWindow([string]$action,$from,$until) {
    if (($from -isnot [int] -and $from -isnot [long]) -or
        ($until -isnot [int] -and $until -isnot [long])) {return $false}
    if ($from -eq 0 -and $until -eq 0) {return $action -cin 'stop','suspend'}
    return $action -ceq 'stop' -and $from -gt 0 -and $until -ge $from -and $until -le [DateTime]::MaxValue.Ticks
}
function Test-InstalledProbe([string]$operation,[bool]$fromCodex,[string[]]$state,[int]$status) {
    return $operation -ceq 'check' -and $fromCodex -and $status -eq 0 -and
        $state.Count -eq 1 -and $state[0] -eq 'installed'
}
try {
    $request = [Console]::In.ReadToEnd() | ConvertFrom-Json
    if (Get-Process vmrun -ErrorAction SilentlyContinue) { Complete-Operation 'BUSY' }
    $p = $request.profile
    $tool = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'VMware\VMware Workstation\vmrun.exe'
    $vm = $p.vmx
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { Complete-Operation 'TOOL_MISSING' }
    $sig = Get-AuthenticodeSignature -LiteralPath $tool
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.GetNameInfo('SimpleName',$false) -notin @('VMware, Inc.','Broadcom Inc.')) {
        Complete-Operation 'TOOL_UNTRUSTED'
    }
    if ($request.operation -eq 'inventory') {
        Assert-VmIdle
        $running = @(& $tool list 2>$null)
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'VM_CHECK_FAILED' }
        $paths = @($running | Where-Object { $_ -match '^[A-Za-z]:\\.+\.vmx\z' })
        Complete-Operation 'OK' ($paths -join [Environment]::NewLine)
    }
    if (!(Test-Path -LiteralPath $vm -PathType Leaf)) { Complete-Operation 'VMX_MISSING' }
    $vmArgs = @()
    $cfg = Join-Path $env:LOCALAPPDATA 'CodexVM\Config'
    if ($p.fromCodex) {
        $c = Get-Content -LiteralPath (Join-Path $cfg 'vmware.json') -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($vm -ne $c.Vmx -or $tool -ne $c.Vmrun -or $p.guestRoot -ne $c.GuestRoot -or $p.encrypted -ne $c.Encrypted) {
            Complete-Operation 'CONFIG_MISMATCH'
        }
    } elseif (($p.encrypted -or $request.operation -notin @('tools','observe','snapshots')) -and $p.credentialId -match '^[a-fA-F0-9]{32}$') {
        Add-Type -AssemblyName System.Security
        $secret = Get-Content -LiteralPath (Join-Path $env:LOCALAPPDATA ('DK-VM-Manager\Credentials\' + $p.credentialId + '.json')) -Raw | ConvertFrom-Json
    }
    if ($p.encrypted) {
        if ($p.fromCodex) {
            $v = Import-Clixml -LiteralPath (Join-Path $cfg 'vm-credential.xml')
            $vmKey = $v.GetNetworkCredential().Password
        } elseif ($secret.vm) { $vmKey = Read-ProtectedValue $secret.vm }
        if (!$vmKey) { Complete-Operation 'AUTH_REQUIRED' }
        $vmArgs = @('-vp', $vmKey)
    }
    if ($request.operation -eq 'snapshots') {
        Assert-VmIdle
        $lines = @(& $tool @vmArgs listSnapshots $vm 2>$null)
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'SNAPSHOT_FAILED' }
        Complete-Operation 'OK' ($lines -join [Environment]::NewLine)
    }
    # Workstation may write the powered-off diagnostic on either stream.
    # Keep native output inside the bridge and never forward diagnostic text.
    try {
        $ErrorActionPreference = 'Continue'
        Assert-VmIdle
        $state = @(& $tool @vmArgs checkToolsState $vm 2>&1 | ForEach-Object { $_.ToString() })
        $status = $LASTEXITCODE
    } finally { $ErrorActionPreference = 'Stop' }
    $powerAction = ''
    if ($request.operation -in 'observe','power') {
        $locked = $false
        $prefix = [regex]::Escape([IO.Path]::GetFileNameWithoutExtension($vm))
        $saved = @([IO.Directory]::EnumerateFiles([IO.Path]::GetDirectoryName($vm),'*.vmss') |
            Where-Object { [IO.Path]::GetFileName($_) -match ('^'+$prefix+'(-[a-f0-9]+)?\.vmss$') })
        if ($state -notcontains 'running') {
            $folder = [IO.Path]::GetDirectoryName($vm)
            # A VMX lock alone may also be an external start in progress. Recheck before starting.
            $recheck = $request.operation -eq 'power' -and $request.data.action -ceq 'start' -and
                (Test-Path -LiteralPath ($vm + '.lck'))
            for ($pass=0; $pass -lt 2; $pass++) {
                if ($pass) { Start-Sleep -Milliseconds 500 }
                $inUse = @([IO.Directory]::EnumerateFileSystemEntries($folder,'*.lck') |
                    Where-Object { $_ -match '\.(vmdk|vmem)\.lck$' }).Count -gt 0
                Assert-VmIdle
                $inventory = @(& $tool list 2>$null)
                $activity = Resolve-VmActivity $vm $inventory $LASTEXITCODE $inUse
                if ($activity -eq 'UNKNOWN') { Complete-Operation 'VM_CHECK_FAILED' }
                $locked = $activity -eq 'ACTIVE'
                if ($locked -or !$recheck) { break }
            }
        }
        $observed = Resolve-PowerState $state $status $locked ($saved.Count -gt 0)
        if ($request.operation -eq 'observe') {
            # Disk locks block another start, but alone cannot prove that the target is running.
            if ($observed -eq 'TOOLS_NOT_READY' -and $inventory -notcontains $vm) { Complete-Operation $observed }
            if ($observed -eq 'TOOLS_NOT_READY' -and $p.fromCodex -and $state -contains 'installed' -and
                $inventory -contains $vm) { Complete-Operation $observed 'installed' }
            if ($observed -eq 'TOOLS_NOT_READY') { Complete-Operation $observed 'running' }
            if ($observed -eq 'UNCONFIRMED') { Complete-Operation 'STOPPED' 'UNCONFIRMED' }
            Complete-Operation $observed
        }
        if (!$p.fromCodex) { Complete-Operation 'UNSUPPORTED' }
        if ($observed -eq 'VM_CHECK_FAILED') { Complete-Operation $observed }
        if ($request.data.action -ceq 'start') {
            if ($observed -notin 'STOPPED','SUSPENDED','UNCONFIRMED') { Complete-Operation 'INVALID_STAGE' }
            $mode = Get-StartMode $tool $request.data.background $request.data.existingWorkstation
            if ($mode -notin 'gui','nogui') { Complete-Operation $mode }
            $changingPower = $true
            Assert-VmIdle
            & $tool @vmArgs start $vm $mode 2>$null | Out-Null
            if ($LASTEXITCODE -ne 0) { Complete-Operation 'POWER_UNCERTAIN' }
            Complete-Operation 'OK' $observed
        } elseif ($request.data.action -cin 'stop','suspend') {
            # No hard fallback. Tools must be available to request an orderly transition.
            if ($observed -eq 'TOOLS_NOT_READY') { Complete-Operation $observed }
            if ($observed -ne 'TOOLS_READY') { Complete-Operation 'INVALID_STAGE' }
            $powerAction = $request.data.action
            if (!(Test-PowerWindow $powerAction $request.data.autoFrom $request.data.autoUntil)) {
                Complete-Operation 'GUEST_BUSY'
            }
        } else { Complete-Operation 'UNSUPPORTED' }
    }
    if ($status -ne 0) { Complete-Operation 'VM_CHECK_FAILED' }
    $installedProbe = Test-InstalledProbe $request.operation $p.fromCodex $state $status
    if ($installedProbe) {
        # Never authenticate to a stopped/suspended VM or infer readiness from an inventory alone.
        Assert-VmIdle
        $inventory = @(& $tool list 2>$null)
        if ((Resolve-VmActivity $vm $inventory $LASTEXITCODE $false) -ne 'ACTIVE') { Complete-Operation 'TOOLS_NOT_READY' }
    } elseif ($state -notcontains 'running') { Complete-Operation 'TOOLS_NOT_READY' }
    if ($request.operation -eq 'tools') { Complete-Operation 'TOOLS_READY' }
    if ($p.fromCodex) {
        $g = Import-Clixml -LiteralPath (Join-Path $cfg 'guest-credential.xml')
        $account = $g.UserName
        $pass = $g.GetNetworkCredential().Password
        if ($account -ne $c.GuestUser) { Complete-Operation 'CONFIG_MISMATCH' }
    } elseif ($secret.guest) {
        $account = Read-ProtectedValue $secret.user
        $pass = Read-ProtectedValue $secret.guest
    }
    if (!$account -or !$pass) { Complete-Operation 'AUTH_REQUIRED' }
    $guestArgs = $vmArgs + @('-gu', $account, '-gp', $pass)
    Assert-VmIdle
    $tasks = @(& $tool @guestArgs listProcessesInGuest $vm 2>$null)
    if ($installedProbe) {
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'TOOLS_NOT_READY' }
        # Read-only RPC can re-establish Tools status on a resumed VM. No guest code before running.
        Assert-VmIdle
        $again = @(& $tool @vmArgs checkToolsState $vm 2>$null)
        if ($LASTEXITCODE -ne 0 -or $again -notcontains 'running') { Complete-Operation 'TOOLS_NOT_READY' }
    }
    if ($LASTEXITCODE -ne 0) { Complete-Operation 'AUTH_FAILED' }
    if ($tasks -match '\b(LogonUI|consent)\.exe\b') { Complete-Operation 'SESSION_LOCKED' }
    if (!($tasks -match '\bexplorer\.exe\b')) { Complete-Operation 'SESSION_UNKNOWN' }
    $probe = @'
$ErrorActionPreference='Stop'
$s = (Get-Process -Id $PID).SessionId
if ($s -eq 0 -or !(Get-Process explorer | Where-Object SessionId -eq $s)) { exit 2 }
if (Get-Process LogonUI,consent -ErrorAction SilentlyContinue | Where-Object SessionId -eq $s) { exit 3 }
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class ConsoleTest {
    [DllImport("kernel32")] public static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(int f,bool b,int a);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr d);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr d,int i,StringBuilder b,int n,out int size);
    public static bool IsNormal(){
        var desktop=OpenInputDesktop(0,false,1);
        if(desktop==IntPtr.Zero) return false;
        try {
            int size;
            var name=new StringBuilder(64);
            return GetUserObjectInformation(desktop,2,name,128,out size) && name.ToString()=="Default";
        } finally { CloseDesktop(desktop); }
    }
    delegate bool Visit(IntPtr w,IntPtr param);
    [DllImport("user32")] static extern bool EnumWindows(Visit callback,IntPtr value);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr w,out int id);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr w,StringBuilder b,int n);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr w,int key,out int v,int n);
    public static bool IdleWindows() {
        return EnumWindows(delegate(IntPtr w,IntPtr param) {
            int id,hidden;
            if (!IsWindowVisible(w) || (DwmGetWindowAttribute(w,14,out hidden,4)==0 && hidden!=0)) return true;
            if (GetWindowThreadProcessId(w,out id)==0) return false;
            try {
                using (var p=System.Diagnostics.Process.GetProcessById(id)) {
                    if (p.ProcessName=="TextInputHost") return true;
                    if (p.ProcessName!="explorer") return false;
                    var b=new StringBuilder(128);
                    if (GetClassName(w,b,128)==0) return false;
                    switch (b.ToString()) {
                        case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd":
                        case "Progman": case "WorkerW": return true;
                    }
                }
            } catch { return false; }
            return false;
        },IntPtr.Zero);
    }
}
"@
if ([ConsoleTest]::WTSGetActiveConsoleSessionId() -ne $s) { exit 2 }
if (![ConsoleTest]::IsNormal()) { exit 3 }
function Test-StartupEpoch([long]$from,[long]$until,[long]$boot,[long]$login) {
    return $from -gt 0 -and $boot -ge $from -and $login -ge $boot -and $login -le $until
}
if ($powerWindow) {
    try {
        $owner=(Get-CimInstance Win32_ComputerSystem -Property UserName).UserName
        if (!$owner -or $owner -ne [Security.Principal.WindowsIdentity]::GetCurrent().Name) {exit 14}
        $all=Get-Process
        $shell=@($all | Where-Object { $_.SessionId -eq $s -and $_.ProcessName -eq 'explorer' })
        if (!$shell.Count) {exit 2}
        if ($powerWindow.autoFrom -gt 0) {
            if ($shell.Count -ne 1) {exit 14}
            $boot=(Get-CimInstance Win32_OperatingSystem -Property LastBootUpTime).LastBootUpTime.ToUniversalTime().Ticks
            $login=$shell[0].StartTime.ToUniversalTime().Ticks
            if (!(Test-StartupEpoch $powerWindow.autoFrom $powerWindow.autoUntil $boot $login)) {exit 14}
        }
        $workRoot="$env:LOCALAPPDATA\CodexVM\"
        foreach ($proc in $all) {
            if ($proc.SessionId -notin 0,$s) {exit 14}
            if ($proc.Id -eq $PID) {continue}
            if ($proc.ProcessName -match '^(powershell(_ise)?|pwsh|cmd|WindowsTerminal|wsl|bash|node|python(w|\d+)?|javaw?|dotnet|msbuild|vstest.*|testhost.*|devenv|code|codex|msvsmon|iisexpress|cargo|go|cmake|ninja|dkvm|DK-VM-.+)$' -or
                ($proc.Path -and $proc.Path.StartsWith($workRoot,[StringComparison]::OrdinalIgnoreCase))) {exit 14}
        }
        if (![ConsoleTest]::IdleWindows()) {exit 14}
        if ([ConsoleTest]::WTSGetActiveConsoleSessionId() -ne $s) {exit 2}
        if (![ConsoleTest]::IsNormal()) {exit 3}
    } catch {exit 14}
}
exit 0
'@
    if ($powerAction) {
        $window = @{autoFrom=$request.data.autoFrom;autoUntil=$request.data.autoUntil} | ConvertTo-Json -Compress
        $payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($window))
        $probe = '$ErrorActionPreference="Stop";$powerWindow=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("' + $payload + '")) | ConvertFrom-Json;if (!$powerWindow) {exit 14};' + $probe
    }
    $query = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($probe))
    if ($query.Length -gt 15000) { Complete-Operation 'LIMIT' }
    Assert-VmIdle
    & $tool @guestArgs runProgramInGuest $vm -interactive 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $query 2>$null | Out-Null
    if ($LASTEXITCODE -eq 3) { Complete-Operation 'SESSION_LOCKED' }
    if ($powerAction -and $LASTEXITCODE -eq 14) { Complete-Operation 'GUEST_BUSY' }
    if ($LASTEXITCODE -ne 0) { Complete-Operation 'SESSION_UNKNOWN' }
    if ($powerAction) {
        $changingPower = $true
        if ($powerAction -ceq 'stop') {
            Assert-VmIdle
            & $tool @vmArgs stop $vm soft 2>$null | Out-Null
        } elseif ($powerAction -ceq 'suspend') {
            Assert-VmIdle
            & $tool @vmArgs suspend $vm soft 2>$null | Out-Null
        } else { Complete-Operation 'UNSUPPORTED' }
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'POWER_UNCERTAIN' }
        Complete-Operation 'OK' $observed
    }
    if ($request.operation -eq 'check') { Complete-Operation 'OK' }
    $data = $request.data
    if ($request.operation -eq 'screenshot') {
        if (Test-Path -LiteralPath $data.path) { Complete-Operation 'CONFLICT' }
        Assert-VmIdle
        & $tool @guestArgs captureScreen $vm $data.path 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'CAPTURE_FAILED' }
        Complete-Operation 'OK'
    }
    function Invoke-GuestStep([string]$step) {
        $safeJob = @{run=$data.run; count=$data.count; sha256=$data.sha256; app=$data.app} | ConvertTo-Json -Compress
        if ($step -eq 'cleanup') { $safeJob = $data | ConvertTo-Json -Compress }
        if ($step -eq 'ui') { $safeJob = $data.job | ConvertTo-Json -Compress -Depth 4 }
        $payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($safeJob))
        $source = '$job=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("' + $payload + '")) | ConvertFrom-Json; $stage="' + $step + '";' + [Environment]::NewLine + $request.guest
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($source))
        if ($encoded.Length -gt 15000) { Complete-Operation 'LIMIT' }
        Assert-VmIdle
        & $tool @guestArgs runProgramInGuest $vm -interactive 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $encoded 2>$null | Out-Null
        if ($step -eq 'ui' -and $LASTEXITCODE -eq 9) { Complete-Operation 'INPUT_UNCERTAIN' }
        if ($step -eq 'ui' -and $LASTEXITCODE -eq 2) { Complete-Operation 'SESSION_UNKNOWN' }
        if ($step -eq 'ui' -and $LASTEXITCODE -in 5,6) { Complete-Operation 'TARGET_CHANGED' }
        if ($step -eq 'ui' -and $LASTEXITCODE -eq 7) { Complete-Operation 'LIMIT' }
        if ($step -eq 'cleanup' -and $LASTEXITCODE -eq 14) { Complete-Operation 'GUEST_BUSY' }
        if ($step -eq 'cleanup' -and $LASTEXITCODE -eq 15) { Complete-Operation 'GUEST_CHANGED' }
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'GUEST_STEP_FAILED' }
    }
    if ($request.operation -eq 'cleanup' -and $p.fromCodex) {
        Invoke-GuestStep 'cleanup'
        Complete-Operation 'OK'
    }
    if ($request.operation -eq 'ui') {
        Invoke-GuestStep 'ui'
        if ($data.job.action -eq 'inspect') {
            if (Test-Path -LiteralPath $data.path) { Complete-Operation 'CONFLICT' }
            $report = $data.job.run + '\ui-' + $data.job.query + '.json'
            Assert-VmIdle
            & $tool @guestArgs CopyFileFromGuestToHost $vm $report $data.path 2>$null | Out-Null
            if ($LASTEXITCODE -ne 0) { Complete-Operation 'TRANSFER_FAILED' }
        }
        Complete-Operation 'OK'
    }
    if ($request.operation -eq 'deploy') {
        Invoke-GuestStep 'prepare'
        Assert-VmIdle
        & $tool @guestArgs CopyFileFromHostToGuest $vm $data.file ($data.run+'\payload.zip') 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { Complete-Operation 'TRANSFER_FAILED' }
        Invoke-GuestStep 'expand'
        if (Test-Path -LiteralPath $data.path) { Complete-Operation 'CONFLICT' }
        Assert-VmIdle
        & $tool @guestArgs CopyFileFromGuestToHost $vm ($data.run+'\result.json') $data.path 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $data.path).Length -gt 4096) { Complete-Operation 'TRANSFER_FAILED' }
        $result = Get-Content -LiteralPath $data.path -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($result.stage -cne 'deployed' -or [long]$result.count -ne $data.count -or $result.sha256 -cne $data.sha256 -or
            $result.runId -cne [IO.Path]::GetFileName($data.run).Substring(3)) {
            Complete-Operation 'INVALID_RECEIPT'
        }
        Complete-Operation 'OK' ([string][long]$result.count)
    }
    if ($request.operation -eq 'launch') {
        Invoke-GuestStep 'launch'
        Complete-Operation 'OK' 'REQUESTED'
    }
    if ($request.operation -eq 'collect') {
        if (Test-Path -LiteralPath $data.path) { Complete-Operation 'CONFLICT' }
        Invoke-GuestStep 'collect'
        Assert-VmIdle
        & $tool @guestArgs CopyFileFromGuestToHost $vm ($data.run+'\result.json') $data.path 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $data.path).Length -gt 4096) { Complete-Operation 'TRANSFER_FAILED' }
        $result = Get-Content -LiteralPath $data.path -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($result.stage -isnot [string] -or $result.stage -cnotin @('deployed','requested') -or
            $result.sha256 -cnotmatch '\A[A-F0-9]{64}\z' -or [long]$result.count -le 0 -or
            ($result.stage -eq 'requested' -and [long]$result.pid -le 0)) { Complete-Operation 'INVALID_RECEIPT' }
        Complete-Operation 'OK' ([string]$result.stage)
    }
    Complete-Operation 'UNSUPPORTED'
} catch {
    if ($changingPower) { Complete-Operation 'POWER_UNCERTAIN' }
    if ($_.FullyQualifiedErrorId -like 'NativeCommandError*') { Complete-Operation 'GUEST_STEP_FAILED' }
    Complete-Operation ('BRIDGE_FAILED_' + $_.InvocationInfo.ScriptLineNumber)
}
