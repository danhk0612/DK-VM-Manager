#Requires -Version 5.1
# WPF를 로드하지 않는다. 저장소의 소스, 매니페스트와 검증표만 읽는다.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$desktop = Join-Path $root 'src\Desktop'
$x = 'http://schemas.microsoft.com/winfx/2006/xaml'
$utf8 = [System.Text.UTF8Encoding]::new($false, $true)
$script:checks = 0

function Assert-UiContract([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "UI 정적 검사 실패 · $Message" }
    $script:checks++
}

function Read-UiSource([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "링크 파일 제외 · $($item.Name)"
    }
    [System.IO.File]::ReadAllText($item.FullName, $utf8)
}

function Read-UiXml([string]$Path) {
    $doc = [System.Xml.XmlDocument]::new()
    $doc.XmlResolver = $null
    $doc.LoadXml((Read-UiSource $Path))
    return $doc
}

function Get-UiTokens([string]$Text, [string]$Pattern) {
    foreach ($m in [regex]::Matches($Text, $Pattern)) { $m.Groups[1].Value }
}

$app = Read-UiXml (Join-Path $desktop 'App.xaml')
Assert-UiContract ($app.DocumentElement.GetAttribute('ThemeMode') -ceq 'System') '기본 Windows 테마'
$globalKeys = @($app.SelectNodes('//*[@*]') | ForEach-Object { $_.GetAttribute('Key', $x) })
# .NET 10 Fluent의 Light, Dark, HC 사전에서 사용하는 키. 앱 자체 키와 구분한다.
$themeKeys = @(
    'CardBackgroundFillColorDefaultBrush', 'SolidBackgroundFillColorSecondaryBrush',
    'DividerStrokeColorDefaultBrush', 'SystemFillColorCautionBrush', 'SystemFillColorCriticalBrush',
    'SystemFillColorSuccessBrush', 'TextFillColorSecondaryBrush'
)
$events = @(
    'Loaded', 'Closing', 'Closed', 'Click', 'Checked', 'Unchecked', 'SelectionChanged', 'SelectedItemChanged',
    'SizeChanged', 'TextChanged', 'PasswordChanged', 'SubmenuOpened', 'PreviewKeyDown', 'KeyDown', 'KeyUp',
    'PreviewMouseRightButtonDown', 'MouseDoubleClick', 'ContextMenuOpening', 'DropDownOpened', 'DpiChanged'
)
$sources = @{}
foreach ($file in Get-ChildItem -LiteralPath $desktop -File -Filter '*.cs') {
    $sources[$file.Name] = Read-UiSource $file.FullName
}
$windows = @{}
$named = @{}
$files = @(Get-ChildItem -LiteralPath $desktop -File -Filter '*.xaml')
foreach ($file in $files) {
    $doc = Read-UiXml $file.FullName
    $class = $doc.DocumentElement.GetAttribute('Class', $x).Split('.')[-1]
    $partial = '\bpartial\s+class\s+' + [regex]::Escape($class) + '\b'
    $code = ($sources.Values | Where-Object { $_ -cmatch $partial }) -join [Environment]::NewLine
    Assert-UiContract ($code.Length -gt 0) "$class 클래스 소스"
    $keys = @(Get-UiTokens $doc.OuterXml 'x:Key="(\w+)"')
    $dynamic = @(Get-UiTokens $code 'Resources\["(\w+)"\]\s*=')
    $names = [System.Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($node in $doc.SelectNodes('//*')) {
        $id = $node.GetAttribute('Name', $x)
        if ($id) {
            Assert-UiContract (-not $names.ContainsKey($id)) "$class 중복 이름 $id"
            $names.Add($id, $node)
        }
        foreach ($attr in $node.Attributes) {
            if ($attr.LocalName -cin $events) {
                $method = '\bvoid\s+' + [regex]::Escape($attr.Value) + '\s*\(\s*object\??\s+\w+\s*,'
                Assert-UiContract ($code -cmatch $method) "$class $($attr.LocalName) → $($attr.Value)"
            }
        }
    }
    $refs = @(Get-UiTokens $doc.OuterXml '(?:ElementName|TargetName|SourceName)\s*=\s*"?(\w+)')
    foreach ($id in $refs) {
        Assert-UiContract ($names.ContainsKey($id)) "$class 이름 참조 $id"
    }
    $static = @(Get-UiTokens $doc.OuterXml '\{StaticResource\s+(\w+)\}')
    $static += @(Get-UiTokens $code '\b(?:Try)?FindResource\("(\w+)"\)')
    $runtime = @(Get-UiTokens $doc.OuterXml '\{DynamicResource\s+(\w+)\}')
    $runtime += @(Get-UiTokens $code '\bSetResourceReference\([^,]+,\s*"(\w+)"\)')
    foreach ($key in $static) {
        Assert-UiContract ($key -cin ($keys + $globalKeys + $themeKeys)) "$class 정적 리소스 $key"
    }
    foreach ($key in $runtime) {
        Assert-UiContract ($key -cin ($keys + $globalKeys + $themeKeys + $dynamic)) "$class 동적 리소스 $key"
    }
    if ($doc.DocumentElement.LocalName -eq 'Window') { $windows[$class] = $doc.DocumentElement }
    $named[$class] = $names
    Write-Output "$class · 이름 $($names.Count), 이름 참조 $($refs.Count), 리소스 참조 $($static.Count + $runtime.Count)"
}
foreach ($key in Get-UiTokens ($sources.Values -join ' ') 'Application\.Current\.FindResource\("(\w+)"\)') {
    Assert-UiContract ($key -cin $globalKeys) "앱 공통 리소스 $key"
}

$main = $sources['MainWindow.xaml.cs']
$actions = $sources['MainWindow.Actions.cs']
$layout = $sources['Layout.cs']
$row = $sources['VmRow.cs']
$window = $windows['MainWindow']
$controls = $named['MainWindow']
foreach ($id in 'Machines','Library','Search','StateFilter','DetailTabs','ColumnMenu','CaptureImage','UnavailableNote') {
    Assert-UiContract ($controls.ContainsKey($id) -and $main -cmatch ("\b" + $id + "\b")) "주 창 연결 $id"
}
$table = $controls['Machines']
$columns = @($table.SelectNodes('./*[local-name()="DataGrid.Columns"]/*'))
$fields = @($columns | ForEach-Object { $_.GetAttribute('SortMemberPath') })
Assert-UiContract ($columns.Count -eq 9) 'VM 목록 열 9개'
foreach ($field in 'Name','PowerText','Os','Tools','Guest','Ai','Current','Recent','Checked') {
    Assert-UiContract ($field -cin $fields -and $row -cmatch ("\bpublic\s+\S+\s+" + $field + "\b")) "열과 행 속성 $field"
}
$rowXml = $window.OuterXml
foreach ($property in 'IsSelected','Foreground') {
    $relative = '{Binding ' + $property + ', RelativeSource={RelativeSource AncestorType=DataGridCell}}'
    Assert-UiContract ($rowXml.Contains($relative)) "선택 행의 시스템 색을 따르는 전원 아이콘 $property"
    $rowXml = $rowXml.Replace($relative, '')
}
Assert-UiContract ($main.Contains('FindResource("ToolbarContent")') -and $window.OuterXml.Contains('Property="IsEnabled" Value="False"')) '비활성 도구 명령 구분'
Assert-UiContract (!$controls.ContainsKey('ClearSearch')) 'Fluent 검색 지우기 버튼 중복 방지'
Assert-UiContract ($window.OuterXml.Contains('Event="ToolTipOpening" Handler="TextTipOpening"') -and
    $main.Contains('RepeatsVisibleText(label)) e.Handled = true;')) '전체 표시된 문구만 중복 도움말 숨김'
Assert-UiContract ($controls['Search'].GetAttribute('AutomationProperties.HelpText').Contains('Ctrl+F') -and
    !$controls['Search'].HasAttribute('ToolTip') -and $controls['SearchHint'].GetAttribute('Text').Contains('Ctrl+F')) '검색 중 열 제목 가림 방지와 보조 기술 설명 유지'
Assert-UiContract ($actions.Contains('Ctrl+F로 이름, 운영체제, 그룹, 프로젝트, 태그를 검색')) 'F1 도움말에 검색 범위 표시'
foreach ($binding in Get-UiTokens $rowXml '\{Binding\s+(\w+)(?=[,}])') {
    if ($binding -cin 'Text','SelectedItem') { continue } # RelativeSource와 ElementName 사용
    Assert-UiContract ($row -cmatch ("\bpublic\s+\S+\s+" + $binding + "\b")) "선택 VM 바인딩 $binding"
}
foreach ($flag in 'IsReadOnly','CanUserSortColumns','CanUserResizeColumns','CanUserReorderColumns','EnableRowVirtualization') {
    Assert-UiContract ($table.GetAttribute($flag) -eq 'True') "목록 설정 $flag"
}
Assert-UiContract ($table.GetAttribute('CanUserDeleteRows') -eq 'False' -and $table.GetAttribute('ClipboardCopyMode') -eq 'None') '기본 행 삭제 및 자동 복사 금지'
Assert-UiContract ($window.GetAttribute('PreviewKeyDown') -ceq 'WindowKeyDown') '창 키 처리기'
$keyboard = [regex]::Match($main, '(?s)\bvoid\s+WindowKeyDown\([^{]+\{(.*?)\n    \}').Groups[1].Value
foreach ($pair in @{F2='rename'; Delete='remove'; Enter='details'; F5='refresh'; F1='help'}.GetEnumerator()) {
    $gesture = $pair.Key
    $command = $pair.Value
    $path = ".//*[@CommandParameter='$command' and @InputGestureText='$gesture']"
    Assert-UiContract ($null -ne $window.SelectSingleNode($path)) "메뉴 단축키 $gesture"
    Assert-UiContract ($keyboard -cmatch ('Key\.' + $gesture + '\b[^\r\n]*"' + $command + '"')) "단축키 동작 $gesture"
}
Assert-UiContract ($keyboard -cmatch 'ModifierKeys\.Control\s*&&\s*e\.Key\s*==\s*Key\.F\b\s*\)\s*SearchClick') 'Ctrl+F 검색'
$escape = [regex]::Match($main, '(?s)\bvoid\s+HandleEscape\([^{]+\{(.*?)\n    \}').Groups[1].Value
Assert-UiContract ($keyboard -cmatch 'Key\.Escape\b.*HandleEscape\(e\.IsRepeat,\s*Machines\.IsKeyboardFocusWithin\)' -and $escape -cmatch 'Search\.Clear\(') 'Esc 검색 취소'
Assert-UiContract ($escape -cmatch '^\s*if \(repeat\) return;' -and $escape -cmatch '(?s)tableFocused && _active > 0.*InvokeAction\("cancel"\)') 'Esc 반복으로 진행 작업 취소 차단'
Assert-UiContract ($main.Contains('AutomationProperties.SetName(CancelJob, hint)') -and $actions.Contains('!ReferenceEquals(current, expected)')) '취소 대상 표시와 같은 VM의 다른 작업 보호'
Assert-UiContract ($keyboard -cmatch 'ParentOf<DataGridRow>' -and $keyboard -cmatch 'Library\.IsKeyboardFocusWithin' -and $keyboard -cmatch '!e\.IsRepeat') '행 포커스와 키 반복 보호'
$remove = [regex]::Match($actions, '(?s)case "remove":(.*?)break;').Groups[1].Value
Assert-UiContract ($remove -cmatch 'Db\.Remove\(p\.Id\)' -and $remove -cnotmatch '(File|Directory)\.Delete|WorkAsync') 'Delete는 등록만 해제'
Assert-UiContract ($layout -cmatch 'LocalPath\.Below\(LayoutDirectory,\s*"layout\.json"\)' -and $layout -cnotmatch 'CredentialId|\.Vmx|LegacyRoot|GuestRoot') '사용자별 배치 정보 분리'

$gate = [regex]::Match($main, '(?s)\bbool\s+Available\([^)]*\)\s*=>\s*([^;]+);').Groups[1].Value
foreach ($command in 'capture','deploy','launch','collect','snapshots') {
    Assert-UiContract ($gate.Contains('"' + $command + '"') -and $window.OuterXml.Contains('CommandParameter="' + $command + '"')) "실제 VM 작업 $command"
}
Assert-UiContract ($gate -cmatch 'Db\.Mock\s*\|\|\s*VMwareBackend\.Enabled\(' -and $gate -cmatch '"capture"\s*\?\s*"screenshot"\s*:\s*action') '모의와 실기 검증 상태 분리'
Assert-UiContract ($main -cmatch 'free\s*&&\s*Available\(action\)' -and $main -cmatch '!Available\(action\)\)\s*return;') '메뉴 표시와 실행 양쪽에서 검증 상태 확인'
$flow = $sources['MainWindow.Development.cs']
Assert-UiContract ($main.Contains('"start" or "stop" or "suspend" => CanPower(action)') -and
    $main.Contains('!vm.FromCodex || !VMwareBackend.Enabled(action)') -and $main.Contains('Power.Suspended')) '실기 전원 제어 대상 확인 및 모의 상태 구분'
Assert-UiContract ($actions.Contains('DevelopmentAsync(p, new(action, p.Id') -and $flow.Contains('request.Action is "stop" or "suspend"') -and
    $flow.Contains('MessageBoxResult.No') -and $flow.Contains('Expected = p')) '전원 변경 시 현재 대상 재확인 및 종료·중지 기본 거부'
foreach ($command in 'development','quick','preview','suspend') {
    Assert-UiContract ($window.OuterXml.Contains('CommandParameter="' + $command + '"') -and $main.Contains('"' + $command + '"')) "개발 작업 연결 $command"
}
Assert-UiContract ($window.OuterXml.Contains('Drop="BuildDropped"') -and $flow.Contains('QuickDialog.DroppedPath')) '파일 드롭과 빠른 실행 연결'
Assert-UiContract ($flow.Contains('new TestSession') -and $flow.Contains('"finish"') -and $flow.Contains('ReadProgressAsync')) '통합 작업 확인, 반환, 진행 상태'
Assert-UiContract ($named['DevelopmentDialog'].ContainsKey('Allow') -and $named['DevelopmentDialog'].ContainsKey('Register') -and
    $named['QuickDialog'].ContainsKey('Apps')) '한 번에 허용 및 실행 파일 선택'
$operations = Read-UiSource (Join-Path $root 'src\Core\Operations.cs')
Assert-UiContract ($operations -cmatch '!db\.Mock\s*&&\s*!VMwareBackend\.Enabled\(r\.Action\)') '공통 서비스 실기 검사'
Assert-UiContract ($named['ProfileDialog']['VmSecret'].LocalName -eq 'PasswordBox' -and $named['ProfileDialog']['GuestSecret'].LocalName -eq 'PasswordBox') '인증 입력 분리'

foreach ($id in 'Read','CaptureAccess','LogAccess','DeployAccess','LaunchAccess','InspectAccess','InputAccess','Trusted') {
    $node = $named['AiDialog'][$id]
    $handler = if ($id -eq 'Trusted') {'ConfigChanged'} else {'AccessChanged'}
    Assert-UiContract ($node.GetAttribute('Checked') -ceq $handler -and $node.GetAttribute('Unchecked') -ceq $handler) "선택 상태 기반 변경 $id"
}
$entry = Read-UiSource (Join-Path $desktop 'App.xaml.cs')
Assert-UiContract ($entry.Contains('OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VMTools", writable: false)') -and
    $entry.Contains('if (tools != null) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;')) '게스트에서만 현재 프로세스의 WPF 렌더링 조정'
Assert-UiContract ($entry -cnotmatch 'SetValue\(|CreateSubKey\(|DeleteSubKey\(') '렌더링 점검에서 시스템 설정 쓰기 금지'
$project = Read-UiXml (Join-Path $desktop 'Desktop.csproj')
$manifest = Read-UiXml (Join-Path $desktop 'app.manifest')
Assert-UiContract ($project.SelectSingleNode('//ApplicationManifest').InnerText -eq 'app.manifest') '매니페스트 연결'
Assert-UiContract ($manifest.SelectSingleNode('//*[local-name()="dpiAwareness"]').InnerText -eq 'PerMonitorV2') '모니터별 DPI 인식'
$level = $manifest.SelectSingleNode('//*[local-name()="requestedExecutionLevel"]')
Assert-UiContract ($level.GetAttribute('level') -eq 'asInvoker' -and $level.GetAttribute('uiAccess') -eq 'false') '실행 수준'
Assert-UiContract ($layout -cmatch 'MonitorFromRect' -and $layout -cmatch 'DpiChanged' -and $layout -cmatch 'ClampToMonitor') '모니터 변경 대응 코드'

# 화면 전체의 이론상 논리 크기만 계산한다. 실제 작업 표시줄, 배율 전환과 그리기 결과는 별도 검증한다.
$matrix = @(Import-Csv -LiteralPath (Join-Path $PSScriptRoot 'ui-matrix.csv') -Encoding UTF8)
$localReport = Join-Path $PSScriptRoot 'ui.csv'
$hasReport = Test-Path -LiteralPath $localReport -PathType Leaf
if ($hasReport) { $report = @(Import-Csv -LiteralPath $localReport -Encoding UTF8) }
$expected = @('1366×768 100%', '1920×1080 100%', '1920×1080 125%', '2560×1440 125%', '3840×2160 150%', '3840×2160 200%')
for ($i = 0; $i -lt $expected.Count; $i++) {
    $testId = 'D' + ($i + 1)
    $test = @($matrix | Where-Object { $_.ID -eq $testId })
    Assert-UiContract ($test.Count -eq 1 -and $test[0].Test -ceq $expected[$i]) "$testId 검증표 해상도와 배율"
    if ($hasReport) {
        $record = @($report | Where-Object { $_.ID -eq $testId })
        Assert-UiContract ($record.Count -eq 1 -and $record[0].Test -ceq $expected[$i]) "$testId 로컬 실측표 해상도와 배율"
    }
    $size = [regex]::Match($test[0].Test, '^(\d+)×(\d+) (\d+)%$')
    $scale = [double]$size.Groups[3].Value / 100
    $width = [Math]::Floor([double]$size.Groups[1].Value / $scale)
    $height = [Math]::Floor([double]$size.Groups[2].Value / $scale)
    foreach ($name in $windows.Keys) {
        $minW = [double]$windows[$name].GetAttribute('MinWidth')
        $minH = [double]$windows[$name].GetAttribute('MinHeight')
        Assert-UiContract ($minW -gt 0 -and $minH -gt 0 -and $minW -le $width -and $minH -le $height) "$testId $name 최소 크기"
    }
    Write-Output "$testId $($test[0].Test) → $width × $height DIP · 창 $($windows.Count)개 최소 크기 산술 대조"
}
Write-Output "PASS · 정적 검사 $script:checks 건. WPF 실행, 실제 화면 배치, 조작 및 DPI 실측은 포함하지 않았습니다."
