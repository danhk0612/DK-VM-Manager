# Guest only. No job fields are interpreted as source or command lines.
$ErrorActionPreference='Stop'
$attempted=$false
function Stop-Input([int]$code) {
    if ($attempted) { exit 9 }
    exit $code
}
try {
    if ((Get-CimInstance Win32_ComputerSystem).Manufacturer -ne 'VMware, Inc.') {Stop-Input 2}
    $a=$job.action
    $run=$job.run
    $app=$job.app
    if (![Environment]::Is64BitProcess -or $a -isnot [string] -or $a -cnotin 'verify','inspect','click','type','key') {exit 4}
    if ($run -isnot [string] -or [IO.Path]::GetDirectoryName($run) -ne "$env:LOCALAPPDATA\CodexVM\Apps" -or
        [IO.Path]::GetFileName($run) -notmatch '\Adk-[a-f0-9]{32}\z' -or $app -isnot [string] -or
        $app -notmatch '\A[^:/]+\.exe\z') {exit 3}
    $file="$run\payload\$app"
    $receipt="$run\result.json"
    if ([IO.Path]::GetFullPath($file) -ne $file) {exit 3}
    foreach ($p in $file,$receipt) {
        while ($p) {
            if ([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) {exit 3}
            $p=[IO.Path]::GetDirectoryName($p)
        }
    }
    $info=Get-Item -LiteralPath $receipt
    if ($info.Length -gt 4096) {exit 3}
    $r=[IO.File]::ReadAllText($receipt) | ConvertFrom-Json
    if ($r.stage -isnot [string] -or $r.stage -cne 'requested' -or
        ($r.pid -isnot [int] -and $r.pid -isnot [long]) -or $r.pid -le 0) {exit 3}
    $process=Get-Process -Id $r.pid
    $sid=(Get-Process -Id $PID).SessionId
    if (!$sid -or $process.SessionId -ne $sid -or !(Get-Process explorer | Where-Object SessionId -eq $sid) -or
        (Get-Process LogonUI,consent -ErrorAction SilentlyContinue | Where-Object SessionId -eq $sid)) {Stop-Input 2}
    if ($a -ceq 'verify') {
        for ($i=0; $i -lt 40 -and !$process.MainWindowHandle -and !$process.HasExited; $i++) {
            Start-Sleep -Milliseconds 250
            $process.Refresh()
        }
    }
    $h=$process.MainWindowHandle
    if (!$h.ToInt64() -or $process.Path -ne $file -or $process.StartTime -gt $info.LastWriteTime) {Stop-Input 5}
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class DKUI {
    [DllImport("kernel32")] public static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern int GetSystemMetrics(int n);
    [DllImport("user32")] public static extern int GetDpiForWindow(IntPtr h);
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(int f,bool b,int a);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr d);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr d,int i,StringBuilder b,int n,out int size);
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [StructLayout(LayoutKind.Explicit,Size=40)]
    struct Input {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public ushort vk;
        [FieldOffset(10)] public ushort scan;
        [FieldOffset(12)] public int flags;
    }
    [DllImport("user32")] static extern uint SendInput(int n, Input[] data,int size);
    public static bool Ready(IntPtr h) {
        IntPtr d=OpenInputDesktop(0,false,1);
        if (d==IntPtr.Zero) return false;
        try {
            int size;
            var name=new StringBuilder(64);
            if(!GetUserObjectInformation(d,2,name,128,out size)||name.ToString()!="Default") return false;
        } finally { CloseDesktop(d); }
        foreach(int key in new[]{16,17,18,91,92}) if(GetAsyncKeyState(key)<0) return false;
        return GetForegroundWindow()==h;
    }
    public static bool Put(IntPtr h,ushort key,ushort scan) {
        var down=new Input { type=1, vk=key, scan=scan, flags=key==0?4:0 };
        var up=down; up.flags|=2;
        return Ready(h) && SendInput(2,new[]{down,up},40)==2;
    }
}
'@
    $ae=[Windows.Automation.AutomationElement]
    $w=[DKUI]::GetSystemMetrics(0)
    $b=[DKUI]::GetSystemMetrics(1)
    $dpi=[DKUI]::GetDpiForWindow($h)
    # Read-only launch verification. Never cache elements or give the window focus.
    if ($a -ceq 'verify') {
        if ([DKUI]::WTSGetActiveConsoleSessionId() -ne $sid -or $process.HasExited -or
            $dpi -le 0 -or $r.runId -cne [IO.Path]::GetFileName($run).Substring(3) -or
            $ae::FromHandle($h).Current.ProcessId -ne $r.pid) {Stop-Input 5}
        exit 0
    }
    function Confirm-Target {
        if ([DKUI]::WTSGetActiveConsoleSessionId() -ne $sid) {Stop-Input 2}
        if ($process.HasExited -or ![DKUI]::Ready($h) -or $dpi -le 0 -or
            [DKUI]::GetSystemMetrics(0) -ne $w -or [DKUI]::GetSystemMetrics(1) -ne $b -or
            [DKUI]::GetDpiForWindow($h) -ne $dpi) {Stop-Input 5}
    }
    Confirm-Target
    $win=$ae::FromHandle($h)
    if ($win.Current.ProcessId -ne $r.pid) {Stop-Input 5}
    $all=$win.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
    if ($a -ceq 'inspect') {
        if ($job.query -isnot [string] -or $job.query -notmatch '\A[a-f0-9]{32}\z') {exit 4}
        $items=@(foreach ($e in $all) {
            $c=$e.Current
            if ($c.ProcessId -eq $r.pid -and $c.AutomationId -and !$c.IsOffscreen -and !$c.IsPassword -and
                $c.AutomationId.Length -le 128 -and $c.AutomationId -notmatch '[\p{C}\p{Zl}\p{Zp}]') {
                @{controlType=$c.ControlType.ProgrammaticName;automationId=$c.AutomationId;enabled=$c.IsEnabled;focused=$c.HasKeyboardFocus}
            }
        })
        $json=@{width=$w;height=$b;dpi=$dpi;hwnd="$h";items=$items} | ConvertTo-Json -Compress -Depth 4
        $bytes=[Text.Encoding]::UTF8.GetBytes($json)
        if ($bytes.Length -gt 65536) {exit 7}
        Confirm-Target
        if ([IO.File]::GetAttributes($run) -band [IO.FileAttributes]::ReparsePoint) {exit 3}
        $out=[IO.File]::Open("$run\ui-$($job.query).json",'CreateNew','Write','None')
        try {$out.Write($bytes,0,$bytes.Length)} finally {$out.Dispose()}
        exit 0
    }
    foreach ($n in $job.width,$job.height,$job.dpi) {
        if ($n -isnot [int] -and $n -isnot [long]) {exit 4}
    }
    if ($job.hwnd -isnot [string] -or "$h" -cne $job.hwnd -or $w -ne $job.width -or $b -ne $job.height -or
        $dpi -ne $job.dpi -or $job.element -isnot [string] -or !$job.element -or $job.element.Length -gt 128) {Stop-Input 5}
    $found=@($all | Where-Object {$_.Current.AutomationId -ceq $job.element})
    if ($found.Count -ne 1) {Stop-Input 6}
    $node=$found[0]
    function Confirm-Element($kind) {
        $c=$node.Current
        if ($c.ProcessId -ne $r.pid -or $c.IsPassword -or !$c.IsEnabled -or $c.IsOffscreen -or $c.BoundingRectangle.IsEmpty -or
            $c.AutomationId -cne $job.element -or $c.ControlType.ProgrammaticName -cne "ControlType.$kind") {Stop-Input 6}
        Confirm-Target
    }
    if ($a -ceq 'click') {
        $inv=$node.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        Confirm-Element Button
        $attempted=$true
        $inv.Invoke()
        exit 0
    }
    $key=0
    if ($a -ceq 'key') {
        if ($job.key -isnot [string] -or $job.key -cnotin 'Enter','Escape') {exit 4}
        $key=if ($job.key -ceq 'Enter') {13} else {27}
        $chars=@(0)
    } else {
        if ($job.text -isnot [string] -or !$job.text -or $job.text.Length -gt 128 -or $job.text -match '[\p{C}\p{Zl}\p{Zp}]') {exit 4}
        $chars=$job.text.ToCharArray()
    }
    foreach ($ch in $chars) {
        Confirm-Element Edit
        if (![object]::Equals($node.GetCurrentPropertyValue($ae::IsPasswordProperty,$true),$false)) {Stop-Input 6}
        if (![Windows.Automation.Automation]::Compare($node,$ae::FocusedElement)) {Stop-Input 6}
        $attempted=$true
        if (![DKUI]::Put($h,$key,[uint16]$ch)) {exit 9}
    }
    exit 0
} catch {Stop-Input 1}
