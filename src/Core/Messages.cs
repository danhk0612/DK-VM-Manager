namespace DK.Vm;

public static class Messages
{
    public static string Describe(string code) => code switch
    {
        "OK" => "작업을 완료했습니다.",
        "NOT_CHECKED" => "아직 검사하지 않았습니다.",
        "TOOL_MISSING" => "VMware Workstation을 찾지 못했습니다. 설치 위치를 확인하세요.",
        "TOOL_UNTRUSTED" => "VMware 도구의 서명을 확인할 수 없습니다. 설치 파일을 확인하세요.",
        "AUTH_REQUIRED" => "인증 설정이 필요합니다. VM 속성에서 확인하세요.",
        "AUTH_FAILED" => "게스트 인증을 확인하지 못했습니다. 계정과 로그인 상태를 확인하세요.",
        "VMX_MISSING" => "VMX가 없습니다. 이동한 파일의 경로를 확인하세요.",
        "VM_CHECK_FAILED" => "VM을 조회하지 못했습니다. 경로와 암호화 설정을 확인하세요.",
        "STOPPED" => "VM 전원이 꺼져 있습니다.",
        "SUSPENDED" => "일시 중지된 VM입니다. 시작을 눌러 재개하세요.",
        "POWER_UNCERTAIN" => "전원 변경 결과를 확인할 수 없습니다. 다시 요청하기 전에 현재 상태를 확인하세요.",
        "WORKSTATION_REQUIRED" => "호스트에서 VMware Workstation 창을 하나 열어 둔 뒤 다시 요청하세요. VM은 자동으로 시작됩니다.",
        "GUEST_BUSY" => "게스트에 실행 중인 작업이 있습니다. 앱과 로그인 세션을 확인하세요.",
        "GUEST_CHANGED" => "파일이 추가되거나 바뀌어 게스트 시험 폴더를 유지했습니다.",
        "SELECT_APP" => "실행 파일이 여러 개입니다. 실행할 EXE를 선택하세요.",
        "INVALID_ARCHIVE" => "ZIP 내부 경로나 파일 구성이 올바르지 않습니다.",
        "NO_DEFAULT" => "개발 설정에서 기본 가상 머신을 선택하세요.",
        "TOOLS_READY" => "VMware Tools가 실행 중입니다.",
        "TOOLS_NOT_READY" => "VMware Tools가 실행 중인지 확인할 수 없습니다. VM과 Tools 상태를 확인하세요.",
        "SESSION_LOCKED" => "게스트가 잠겨 있거나 보안 화면이 열렸습니다. 작업을 중단했습니다.",
        "SESSION_UNKNOWN" => "대화형 세션을 확인할 수 없습니다. 게스트 로그인을 확인하세요.",
        "CONFIG_MISSING" => "기존 CodexVM 설정을 찾지 못했습니다. 직접 등록할 수 있습니다.",
        "CONFIG_MISMATCH" => "등록 정보와 기존 설정이 다릅니다. 원본을 확인하세요.",
        "DUPLICATE" => "이미 등록한 VM입니다. 기존 항목의 속성을 확인하세요.",
        "BUSY" => "다른 작업에서 사용 중입니다. 작업이 끝난 뒤 다시 시도하세요.",
        "STALE" => "다른 창에서 설정이 바뀌었습니다. 목록을 새로 고치세요.",
        "INVALID_PROJECT" => "프로젝트 이름, 빌드 폴더 또는 실행 파일을 확인하세요.",
        "INVALID_PATH" or "LINK_BLOCKED" => "허용 경로를 벗어났거나 링크가 포함됐습니다. 로컬 경로를 확인하세요.",
        "NOT_ALLOWED" => "등록 상태와 이 작업에 허용된 권한을 확인하세요.",
        "TIMEOUT" => "제한 시간이 지났습니다. 다시 실행하기 전에 실제 결과를 확인하세요.",
        "INPUT_UNCERTAIN" => "입력 도중 중단됐을 수 있습니다. 재전송하지 말고 게스트 화면과 작업 기록을 확인하세요.",
        "TARGET_CHANGED" => "대상 앱, 입력 포커스 또는 화면 배율이 바뀌었습니다. 창을 다시 확인하세요.",
        "INVALID_RECEIPT" => "게스트가 보낸 파일 수나 전송 기록이 일치하지 않습니다. 실행을 중단했습니다.",
        "TRANSFER_FAILED" => "파일 전송 또는 결과 회수에 실패했습니다. 게스트의 작업 경로와 여유 공간을 확인하세요.",
        "GUEST_STEP_FAILED" => "게스트 작업을 완료하지 못했습니다. 앱 상태와 작업 폴더를 확인하세요.",
        "CAPTURE_FAILED" => "화면을 가져올 수 없습니다. 대화형 게스트와 Tools 상태를 확인하세요.",
        "LIMIT" => "파일 수 또는 크기 제한을 초과했습니다. 전송 폴더와 결과 크기를 확인하세요.",
        "NO_RESULT" => "선택한 프로젝트에서 성공한 전송 기록이 없습니다.",
        "LEASE_EXPIRED" => "사용권이 만료됐습니다. 작업을 종료하고 다시 시작하세요.",
        "REVIEW_REQUIRED" => "직전 작업의 종료 여부를 확인한 뒤 작업 기록에서 사용권을 회수하세요.",
        "INVALID_STAGE" => "이 작업의 전송 또는 실행 단계를 확인하세요. 같은 작업을 중복 실행할 수 없습니다.",
        "PRIVATE_FILE" => "개인 자료가 포함될 수 있는 파일을 발견했습니다. 전용 빌드 폴더를 선택하세요.",
        "ARTIFACT_MISSING" => "폴더가 비어 있거나 등록한 실행 파일을 찾지 못했습니다.",
        "SNAPSHOT_FAILED" => "스냅샷 목록을 조회할 수 없습니다. VM 잠금과 접근 권한을 확인하세요.",
        "PACK_CANCELLED" or "CANCELLED" => "작업을 취소했습니다. 이미 시작한 게스트 작업은 실행 중일 수 있습니다.",
        "UNSUPPORTED" => "이 환경에서 검증되지 않아 사용할 수 없습니다.",
        "INVALID_DATA" => "저장된 데이터를 읽을 수 없습니다. 파일 형식과 백업을 확인하세요.",
        _ => "작업을 마치지 못했습니다. 경로, 접근 권한과 현재 상태를 확인하세요."
    };
    public static string Code(Exception error) => error switch
    {
        VmException vm => vm.Code,
        OperationCanceledException => "CANCELLED",
        UnauthorizedAccessException => "ACCESS_DENIED",
        IOException => "IO_ERROR",
        _ => "FAILED"
    };
}
