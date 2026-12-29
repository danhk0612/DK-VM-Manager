# DK-VM-Manager

**[Windows x64용 0.2.0 r4 다운로드 (ZIP)](https://github.com/danhk0612/DK-VM-Manager/releases/download/v0.2.0/DK-VM-Manager-0.2.0-r4-win-x64.zip)** · [SHA-256](https://github.com/danhk0612/DK-VM-Manager/releases/download/v0.2.0/DK-VM-Manager-0.2.0-r4-win-x64.zip.sha256) · [릴리스 노트](https://github.com/danhk0612/DK-VM-Manager/releases/tag/v0.2.0)

VMware Workstation의 Windows 가상 머신에 개발 중인 프로그램을 보내고, 실행 화면과 결과를 확인하는 로컬 테스트 도구입니다. 관리 앱과 명령줄 도구, AI 클라이언트용 MCP 서버를 함께 제공합니다.

## 처음 사용하기

1. 위 ZIP과 SHA-256 파일을 받습니다. 앱과 CLI는 코드 서명되어 있지 않습니다. 압축을 풀기 전에 PowerShell에서 아래 명령으로 계산한 값과 SHA-256 파일의 첫 번째 값을 비교하세요.

   ```powershell
   Get-FileHash '.\DK-VM-Manager-0.2.0-r4-win-x64.zip' -Algorithm SHA256
   ```

2. 값이 일치하면 새 폴더에 **전체 압축을 풀고** `cli` 폴더를 유지하세요. 별도 .NET 설치는 필요 없습니다. VM 없이 둘러보려면 실행 파일이 있는 폴더에서 아래 명령을 사용하세요.

   ```powershell
   .\DK-VM-Manager.exe --demo
   .\cli\dkvm.exe --probe --demo --json
   ```

3. 실제 VM은 별도로 준비하세요. VMware Workstation에서 Windows 게스트를 시작하고 VMware Tools와 로그인 상태를 확인합니다. 관리 앱을 일반 모드로 열고 **파일 → VM 등록**에서 VMX를 선택합니다.
4. **연결 검사**를 마치고 **속성 → 프로젝트**에서 전송할 빌드 폴더와 실행 파일을 지정하세요. [사용 안내](INSTALL.md)에 전송부터 결과 확인, 사용권 반환까지 정리했습니다.

## 0.2.0 r4에서 가능한 작업

| 사용 환경 | 할 수 있는 일 |
| --- | --- |
| 직접 등록한 VMware VM | 목록·상태 확인, 등록 프로젝트의 파일 전송과 실행, 화면 캡처, 실행 기록 확인 |
| 기존 CodexVM 설정을 참조하는 VM | 위 기능과 함께 전원 제어, 프로젝트 없는 빠른 실행, 대상 창 확인과 입력 |
| CLI·MCP | 조회를 허용한 VM과 부여한 권한 범위에서 작업. 같은 VM은 한 작업이 사용권을 갖고, 다른 작업은 반환 후 다시 요청 |

AI 연결은 선택 사항입니다. 개발 기능을 모두 허용하면 게스트에서 프로그램과 입력을 제어하고 화면 전체를 캡처할 수 있습니다. 테스트 전용 VM과 전송용 폴더를 사용하세요. VMware 인증 작업 중에는 프로세스 인수에 자격 정보가 일시 노출될 수 있습니다.

MCP로 전원을 켜거나 재개하려면 호스트에 VMware Workstation 창을 미리 열어 두세요. Windows 자동 로그인은 게스트에 별도로 설정해야 합니다. 잠긴 화면은 직접 로그인해야 하며, 다른 작업이 감지되면 정상 종료를 보류합니다. VM 생성, Hyper-V 연결, 자동 순번 대기는 이 버전에 포함되지 않습니다.

## 검증 범위

Windows 11 게스트 한 대와 VMware Workstation 17.5.0에서 기존 CodexVM 설정과 자동 로그인을 사용해 r4를 시험했습니다. 전원이 꺼진 상태에서 `vm_test`를 호출해 첫 화면을 확인하기까지 81.3초, 시험 앱의 버튼을 눌러 `19 + 23 = 42`를 확인하고 앱과 연결을 닫고 사용권을 반환하기까지 총 140.7초가 걸렸습니다. 한 환경에서 한 번 측정한 결과입니다.

## 소스에서 빌드하기

Windows x64, PowerShell 7, .NET SDK 10.0.405가 필요합니다. 저장소 루트에서 다음 명령으로 잠금 파일에 맞춰 의존성을 복원하고 빌드, 기본 검사, 패키지 검증을 실행합니다.

```powershell
pwsh -NoProfile -File .\tools\Verify.ps1 -Package
```

패키지는 `artifacts`에 생성됩니다. 실제 VM을 사용하는 별도 검사는 승인된 시험 VM의 VMX 경로를 `DKVM_TEST_VMX` 환경 변수로 명시해야 합니다. 개인 설정, 인증 정보, VM 이미지와 VMware 프로그램은 배포 파일에 포함되지 않습니다.

[사용 안내](INSTALL.md) · [제삼자 구성요소 및 고지](THIRD-PARTY-NOTICES.md)
