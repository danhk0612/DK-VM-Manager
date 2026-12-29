# LayoutProbe · 게스트 전용 WPF 레이아웃 회귀 검사

게스트에 설치된 Windows의 WPF 엔진과 글꼴로 실제 제품 XAML을 **가상 화면 크기와 배율에 맞춰 렌더링**한다. 화면 배율, 해상도, 고대비, 창 위치, 입력 장치 또는 클립보드를 변경하지 않는다. 창을 화면에 띄우지 않으며 실제 모니터에서의 배치와 DPI 전환은 별도 검증 대상이다.

## 호스트에서 빌드

저장소 루트에서 아래 명령만 사용한다. 호스트에서는 실행하지 않는다.

~~~powershell
dotnet build tests/LayoutProbe/LayoutProbe.csproj -c Release
dotnet build tests/LayoutProbe/LayoutProbe.csproj -c Release -r win-x64 --self-contained true --no-restore
~~~

두 번째 빌드의 출력 폴더 <code>tests/LayoutProbe/bin/Release/net10.0-windows/win-x64</code> 전체를 지정 게스트의 새 작업 폴더로 전달한다. 동일한 자체 포함 WindowsDesktop 런타임을 별도 복사한 시험 폴더가 있으면 이 출력의 <code>DK-VM-LayoutProbe.*</code> 네 파일만 추가할 수 있다. 기존 앱이나 설치 폴더에 덮어쓰지 않는다. 외부 NuGet 패키지는 없다.

## 지정 VMware 게스트에서만 실행

새로 전달한 시험 폴더에서 실행한다. 인수에는 매번 새 32자리 GUID를 지정한다.

~~~powershell
$id = [Guid]::NewGuid().ToString('N')
$process = Start-Process -FilePath '.\DK-VM-LayoutProbe.exe' -ArgumentList @('--guest-layout', $id) -WindowStyle Hidden -Wait -PassThru
$process.ExitCode
Get-Content -LiteralPath ".\Layout-$id\summary.csv" -Encoding UTF8
~~~

VMware Tools의 VMTools 서비스 등록과 새 출력 폴더 생성을 확인한다. 동일한 실행 ID를 재사용하지 않는다. 실제 제품의 시작 코드와 PowerShell 리소스를 제외하고 창 XAML, 코드 비하인드 및 모델을 이 프로젝트에 연결해 컴파일한다. 새 출력 폴더 안의 모의 카탈로그만 사용하며 작업 기록은 메모리에 500건을 구성한다. 실제 VM 명령, Codex 설정 변경, 계정 인증을 수행하지 않는다.

## 결과 해석

- 각 배율에서 전체 화면 크기의 메인 콘텐츠, 최소 크기 메인 창, 신규 등록, 게스트 경로 오류 안내, 프로젝트 속성, 인증 실패 결과, AI 권한, 작업 기록과 개발 설정, 빠른 실행, 화면 미리보기를 검사한다. 검증표 D1~D6의 여섯 조합으로 총 66개 장면이다.
- 개발 설정은 사용자 범위의 모의 변경 미리보기와 입력값 검사를 확인한다. 빠른 실행은 시험 폴더 안의 텍스트 파일 두 개로 단일·다중 실행 파일 선택을 검증한다. 파일 이름은 EXE로 끝나지만 실행하지 않는다. 화면 미리보기는 합성 이미지를 갱신하고 비교·배율 전환을 검사한다.
- 전체 화면 장면은 디스플레이 전체를 가상 클라이언트 영역으로 본다. 신규 등록은 기본 크기, 나머지 창은 최소 크기에서 Windows의 해당 DPI용 일반 창 테두리와 제목 표시줄 치수를 뺀다. 작업 표시줄은 모델링하지 않는다.
- WPF 루트에 [SetRootDpi](https://learn.microsoft.com/en-us/dotnet/api/system.windows.media.visualtreehelper.setrootdpi?view=windowsdesktop-10.0)를 적용해 배치를 다시 계산한다. [RenderTargetBitmap](https://learn.microsoft.com/en-us/dotnet/api/system.windows.media.imaging.rendertargetbitmap.-ctor?view=windowsdesktop-10.0)으로 PNG를 저장하고 크기, DPI 메타데이터, 단색 여부를 확인한다.
- 실제 화면 정보는 <code>report.json</code>의 <code>guest</code>에만 있다. <code>samples</code>는 가상 렌더링 결과다. <code>summary.csv</code>는 장면마다 갱신하며 <code>report.json</code>은 마지막에 기록한다. PNG와 함께 대조한다.
- 컨트롤 경계 잘림, 버튼 간 겹침, 같은 패널의 글자 겹침, 생략 표시를 해제한 텍스트의 필요 크기와 실제 가용 크기 차이를 검사한다. 2 DIP 이하의 차이는 반올림 여유로 둔다. 의도한 말줄임 및 스크롤로 가려진 범위는 별도 집계한다. 검사 결과의 좌표는 클라이언트 영역 기준 DIP다.
- 같은 실행의 `report.json`에 있는 `workflow`는 화면에 띄우지 않은 WPF 컨트롤의 상태 전이를 기록한다. 500대 목록 갱신과 검색·필터, 마법사 오류와 수정, 가져오기 읽기 전용 상태, 권한 연쇄 해제, 모의 진단과 이력 필터를 확인한다. 전경 창에서 사용자가 누른 결과와 구분한다.
- 0은 자동 검사 통과, 1은 PNG 검토 필요, 2는 시험 오류다. 64는 잘못된 인수, 65는 게스트 서비스 미확인, 66은 출력 폴더 생성 불가, 67은 시작 실패다. 1 또는 2이면 <code>findings</code>, <code>stage</code>, <code>error</code>를 확인한다.

검사 범위는 현재 화면에 배치한 주요 컨트롤과 텍스트다. 스크롤 밖의 내용, 실제 창 프레임, 포커스 이동, 팝업과 단축키, 고대비 전환, 다중 모니터 이동 및 실제 운영체제 배율 변경은 판정할 수 없다. 시각적 완성도와 상호작용은 실제 게스트에서 별도로 확인한다.
