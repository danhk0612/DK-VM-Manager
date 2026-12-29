using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

public partial class AiDialog : Window
{
    readonly Catalog db;
    readonly Func<CancellationToken, Task<string>> probe;
    Profile? profile;
    CodexConfig? config;
    ConfigPreview? preview;
    CancellationTokenSource? active;
    bool ready, closing;

    public string ConnectionStatus { get; private set; } = "MCP 미확인";

    public AiDialog(Catalog db, Profile? p, Func<CancellationToken, Task<string>> probe)
    {
        this.db = db;
        profile = p;
        this.probe = probe;
        InitializeComponent();
        Subject.Text = p?.Name ?? "Windows Codex 설정 미리보기";
        Subject.ToolTip = Subject.Text;
        if (db.Mock)
        {
            Title += " — 모의 환경";
            Scope.IsEnabled = ProjectScope.IsEnabled = false;
            CopyCommands.IsEnabled = CopyInstructions.IsEnabled = Export.IsEnabled = false;
            CommandManager.AddPreviewExecutedHandler(this, (_, e) =>
            {
                if (e.Command == ApplicationCommands.Copy || e.Command == ApplicationCommands.Cut)
                    e.Handled = true;
            });
        }
        if (p == null)
        {
            ConfigPage.IsSelected = true;
            PermissionPage.IsEnabled = CheckPage.IsEnabled = HandoffPage.IsEnabled = false;
        }
        else LoadAccess();
    }

    void DialogLoaded(object sender, RoutedEventArgs e)
    {
        ready = true;
        ShowPage();
    }

    void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && e.OriginalSource == Pages) ShowPage();
    }

    void ShowPage()
    {
        if (ConfigPage.IsSelected || CheckPage.IsSelected) RefreshPreview();
        if (HandoffPage.IsSelected) RefreshHandoff();
        Feedback.Text = profile == null ? "가상 머신을 선택해 다시 열면 설정을 적용할 수 있습니다."
            : db.Mock ? "모의 환경에서는 복사와 내보내기를 사용할 수 없습니다."
            : ConfigPage.IsSelected ? "한 서버를 여러 VM이 공유합니다. 적용 전까지 설정 파일은 변경되지 않습니다."
            : HandoffPage.IsSelected ? "내보내기는 새 Markdown 파일만 만듭니다. 기존 AGENTS.md는 그대로 둡니다."
            : CheckPage.IsSelected ? "Windows Codex에서 직접 연결하고 도구를 호출한 결과는 별도로 확인해야 합니다."
            : "권한 변경은 이 VM에만 적용됩니다.";
    }

    bool Enabled(string action) => db.Mock || VMwareBackend.Enabled(action);

    void LoadAccess()
    {
        if (profile == null) return;
        var item = new VmRow(profile);
        SavedAccess.Text = $"저장된 권한 · {item.Allowed}";
        Read.IsChecked = profile.Ai.HasFlag(Access.Read);
        CaptureAccess.IsChecked = profile.Ai.HasFlag(Access.Capture);
        LogAccess.IsChecked = profile.Ai.HasFlag(Access.Logs);
        DeployAccess.IsChecked = profile.Ai.HasFlag(Access.Deploy);
        LaunchAccess.IsChecked = profile.Ai.HasFlag(Access.Launch);
        InspectAccess.IsChecked = profile.Ai.HasFlag(Access.Inspect);
        InputAccess.IsChecked = profile.Ai.HasFlag(Access.Input);
        UpdateAccess();
    }

    void ResetAccess(object sender, RoutedEventArgs e)
    {
        try
        {
            if (profile == null) return;
            profile = db.Get(profile.Id);
            Subject.Text = profile.Name;
            Subject.ToolTip = Subject.Text;
            LoadAccess();
            Feedback.Text = "저장된 권한을 다시 불러왔습니다.";
        }
        catch (Exception ex) { Feedback.Text = Messages.Describe(Messages.Code(ex)); }
    }

    bool updatingAccess;

    void AccessChanged(object sender, RoutedEventArgs e)
    {
        // UI Automation toggles IsChecked without raising a mouse Click event.
        if (!ready || updatingAccess) return;
        updatingAccess = true;
        try { UpdateAccess(); }
        finally { updatingAccess = false; }
    }

    void UpdateAccess()
    {
        bool read = Read.IsChecked == true;
        void Option(CheckBox box, TextBlock note, string action, string explanation, bool prerequisite)
        {
            bool available = Enabled(action) && (db.Mock || !GuestWindow.IsUiAction(action) || profile?.FromCodex == true);
            box.IsEnabled = read && available && prerequisite;
            if (!box.IsEnabled) box.IsChecked = false;
            note.Text = available ? explanation : "실기 검증 전까지 사용할 수 없습니다.";
        }
        Option(CaptureAccess, CaptureNote, "screenshot", "게스트 화면에 표시된 내용을 전달합니다.", true);
        Option(LogAccess, LogNote, "collect", "지정한 프로젝트의 전송·시작 영수증만 가져옵니다.", true);
        Option(DeployAccess, DeployNote, "deploy", "등록한 프로젝트의 산출물을 게스트에 전송합니다.", true);
        Option(LaunchAccess, LaunchNote, "launch", "배포 허용 후 지정한 프로그램을 실행할 수 있습니다.", DeployAccess.IsChecked == true);
        Option(InspectAccess, InspectNote, "inspect", "이 작업에서 실행한 앱의 요소 ID와 형식을 조회합니다.", LaunchAccess.IsChecked == true);
        Option(InputAccess, InputNote, "click", "확인한 버튼과 편집칸만 조작합니다. 민감한 값은 입력하지 마세요.", InspectAccess.IsChecked == true);
        var access = Selection();
        if (!db.Mock && profile?.FromCodex == false) InspectNote.Text = InputNote.Text = "창 조회와 입력은 기존 CodexVM 참조에서만 지원합니다.";
        var availableTools = Tools(access);
        if (profile?.Development?.Enabled == true)
        {
            const string disabled = "개별 권한을 줄여 저장하면 개발 모드와 빠른 실행 도구가 비활성화됩니다.";
            if (access == Development.All)
            {
                if (Feedback.Text == disabled) Feedback.Text = "개발 모드의 전체 권한을 유지합니다.";
                availableTools = [.. availableTools, .. CodexConfig.QuickTools];
                DeployNote.Text = "등록한 프로젝트와 개발 전송함의 빌드를 게스트에 전송합니다.";
            }
            else Feedback.Text = disabled;
        }
        EligibleTools.Text = read ? string.Join(", ", availableTools) : "차단됨 · 이 VM은 목록에도 표시되지 않습니다.";
        SaveAccess.IsEnabled = profile != null && access != profile.Ai && active == null;
    }

    Access Selection()
    {
        if (Read.IsChecked != true) return Access.None;
        Access result = Access.Read;
        if (CaptureAccess.IsChecked == true) result |= Access.Capture;
        if (LogAccess.IsChecked == true) result |= Access.Logs;
        if (DeployAccess.IsChecked == true) result |= Access.Deploy;
        if (LaunchAccess.IsChecked == true) result |= Access.Launch;
        if (InspectAccess.IsChecked == true) result |= Access.Inspect;
        if (InputAccess.IsChecked == true) result |= Access.Input;
        return result;
    }

    string[] Tools(Access access)
    {
        var extras = new List<string>();
        if (access.HasFlag(Access.Capture) && Enabled("screenshot")) extras.Add("vm_screenshot");
        if (access.HasFlag(Access.Logs) && Enabled("collect")) extras.Add("vm_collect_logs");
        if (access.HasFlag(Access.Deploy) && Enabled("deploy"))
        {
            extras.Add("vm_deploy");
            if (access.HasFlag(Access.Launch) && Enabled("launch")) extras.Add("vm_launch");
        }
        if (access.HasFlag(Access.Inspect) && Enabled("inspect")) extras.Add("vm_inspect_ui");
        if (access.HasFlag(Access.Input))
            foreach (string action in new[] { "click", "type", "key" })
                if (Enabled(action)) extras.Add("vm_" + action);
        return extras.Count == 0 ? ["vm_list", "vm_status"]
            : ["vm_list", "vm_status", "vm_acquire", "vm_renew", "vm_release", .. extras];
    }

    bool Confirm(string text) => MessageBox.Show(this, text, Title, MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    void SaveAccessClick(object sender, RoutedEventArgs e)
    {
        if (profile == null || active != null) return;
        Access selected = Selection();
        if (selected == profile.Ai) return;
        if ((selected & ~profile.Ai) != 0)
        {
            string details = new VmRow(profile with { Ai = selected }).Allowed;
            if (!Confirm($"‘{profile.Name}’의 CLI 및 MCP 권한을 확대할까요?\n\n저장할 권한 · {details}")) return;
        }
        try
        {
            db.SetAccess(profile, selected);
            profile = db.Get(profile.Id);
            LoadAccess();
            Feedback.Text = selected == Access.None ? "이 VM에 대한 AI 접근을 차단했습니다."
                : "권한을 저장했습니다. 필요한 도구가 Codex 설정에도 등록되어 있는지 확인하세요.";
        }
        catch (Exception ex) { Feedback.Text = Messages.Describe(Messages.Code(ex)); }
    }

    void ConfigChanged(object sender, RoutedEventArgs e)
    {
        if (ready) RefreshPreview();
    }

    static string LocalTarget(string input)
    {
        string path = LocalPath.Check(input);
        if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new VmException("INVALID_PATH");
        return LocalPath.Plain(path);
    }

    void SelectFolder(object sender, RoutedEventArgs e)
    {
        if (db.Mock || Scope.SelectedIndex != 1) return;
        try
        {
            var picker = new OpenFolderDialog { Title = "Codex 프로젝트 루트 선택", DereferenceLinks = false };
            if (picker.ShowDialog(this) != true) return;
            Trusted.IsChecked = false;
            ProjectFolder.Text = "";
            ProjectFolder.Text = LocalTarget(picker.FolderName);
            Feedback.Text = "선택한 폴더의 신뢰 여부를 확인하세요.";
        }
        catch { Feedback.Text = "링크가 없는 로컬 프로젝트 폴더를 선택하세요."; }
        RefreshPreview();
    }

    void PreviewClick(object sender, RoutedEventArgs e) => RefreshPreview();

    void RefreshPreview()
    {
        config = null;
        preview = null;
        Apply.IsEnabled = false;
        Target.Text = Changes.Text = Reason.Text = "";
        Registration.Text = ConfigState.Text = "등록 미확인";
        bool project = !db.Mock && Scope.SelectedIndex == 1;
        var action = ActionChoice.SelectedIndex switch
        {
            1 => ConfigAction.Remove, 2 => ConfigAction.Restore, _ => ConfigAction.Register
        };
        ProjectFields.Visibility = project ? Visibility.Visible : Visibility.Collapsed;
        ToolFields.Visibility = action == ConfigAction.Register ? Visibility.Visible : Visibility.Collapsed;
        if (project && (Trusted.IsChecked != true || ProjectFolder.Text.Length == 0))
        {
            Reason.Text = "프로젝트 루트를 선택하고 신뢰 여부를 확인하면 변경 내용을 볼 수 있습니다.";
            return;
        }
        try
        {
            config = db.Mock
                ? CodexConfig.User(App.CliPath, db.Root, Path.Combine(db.Root, "DemoCodex"), demo: true)
                : project ? CodexConfig.Project(App.CliPath, ProjectFolder.Text, true) : CodexConfig.User(App.CliPath);
            Access union = Access.Read;
            if (action == ConfigAction.Register && Preset.SelectedIndex == 1)
                foreach (var p in db.All().Where(x => x.Ai.HasFlag(Access.Read)))
                    union |= db.Mock || p.FromCodex ? p.Ai : p.Ai & ~(Access.Inspect | Access.Input);
            var allowed = Tools(union);
            if (action == ConfigAction.Register && Preset.SelectedIndex == 1 && new Development(db).Available)
                allowed = [.. allowed, .. CodexConfig.QuickTools];
            preview = config.Preview(action, allowed);
            Target.Text = (db.Mock ? "모의 설정 · " : "대상 · ") + preview.Target;
            Changes.Text = preview.Diff;
            Reason.Text = preview.Reason;
            Registration.Text = preview.Registered ? "등록됨" : preview.CanApply ? "미등록" : "등록 미확인";
            ConfigState.Text = (db.Mock ? "모의 설정 · " : project ? "프로젝트 · " : "사용자 · ") + Registration.Text;
            Apply.IsEnabled = preview.CanApply && profile != null && active == null;
        }
        catch (Exception ex) { Reason.Text = Messages.Describe(Messages.Code(ex)); }
    }

    void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (profile == null || config == null || preview is not { CanApply: true } || active != null) return;
        string task = preview.Action switch
        {
            ConfigAction.Remove => "MCP 등록 해제", ConfigAction.Restore => "직전 백업 복원", _ => "MCP 등록 및 갱신"
        };
        if (!Confirm($"{task} 작업을 적용할까요?\n\n{preview.Target}\n\n{preview.Reason}")) return;
        try
        {
            config.Apply(preview, true);
            Feedback.Text = db.Mock ? "모의 설정에 적용했습니다."
                : "설정을 적용했습니다. Windows Codex에서 도구를 확인하고 필요하면 새 대화에서 연결하세요.";
        }
        catch (Exception ex) { Feedback.Text = Messages.Describe(Messages.Code(ex)); }
        RefreshPreview();
    }

    async void ProbeClick(object sender, RoutedEventArgs e)
    {
        if (profile == null) return;
        if (active != null) { active.Cancel(); return; }
        using var source = new CancellationTokenSource();
        active = source;
        ServerState.Text = ClientState.Text = ToolsState.Text = CallState.Text = "미확인";
        ProbeResult.Text = "서버 시작과 로컬 SDK 통신을 확인하고 있습니다.";
        Probe.Content = "검사 취소";
        Progress.Visibility = Visibility.Visible;
        Apply.IsEnabled = SaveAccess.IsEnabled = false;
        try
        {
            string result = await probe(source.Token);
            ShowProbeResult(source.IsCancellationRequested ? "CANCELLED" : result);
        }
        catch (OperationCanceledException) { ShowProbeResult("CANCELLED"); }
        catch { ShowProbeResult("FAILED"); }
        finally
        {
            active = null;
            Progress.Visibility = Visibility.Collapsed;
            Probe.Content = "다시 검사(_T)";
            Apply.IsEnabled = preview?.CanApply == true && profile != null;
            UpdateAccess();
            if (closing) Close();
        }
    }

    void ShowProbeResult(string code)
    {
        if (code is "OK" or "MCP_TOOLS" or "MCP_CALL") ServerState.Text = ClientState.Text = "성공";
        if (code == "MCP_START") ServerState.Text = "실패";
        if (code is "OK" or "MCP_CALL") ToolsState.Text = "성공";
        if (code == "MCP_TOOLS") ToolsState.Text = "실패";
        if (code == "MCP_CALL") CallState.Text = "실패";
        if (code == "OK") CallState.Text = "성공";
        ProbeResult.Text = code switch
        {
            "OK" => "로컬 SDK에서 vm_list를 호출했습니다. Windows Codex 연결과 호출 결과는 미검증입니다.",
            "TOOL_MISSING" => "dkvm.exe를 찾지 못했습니다. 게시 폴더에 실행 파일이 있는지 확인하세요.",
            "MCP_START" => "서버를 시작하지 못했습니다. 실행 파일과 필요한 런타임을 확인하세요.",
            "MCP_TOOLS" => "도구 목록을 확인하지 못했습니다. 서버 버전과 지원 도구를 확인하세요.",
            "MCP_CALL" => "vm_list 호출에 실패했습니다. 서버와 설정 상태를 확인하세요.",
            "CANCELLED" => "검사를 취소했습니다.",
            "TIMEOUT" => "제한 시간 안에 연결을 확인하지 못했습니다.",
            _ => "검사 결과를 확인할 수 없습니다. 설치 폴더와 실행 권한을 확인하세요."
        };
        ConnectionStatus = code switch
        {
            "OK" => "로컬 MCP 통과 · Codex 미검증",
            "CANCELLED" => "MCP 검사 취소",
            _ => "로컬 MCP 확인 실패"
        };
    }

    void DialogClosing(object? sender, CancelEventArgs e)
    {
        if (active == null) return;
        e.Cancel = true;
        closing = true;
        active.Cancel();
    }

    void RefreshHandoff()
    {
        if (profile == null) return;
        string command = "& '" + App.CliPath.Replace("'", "''") + "'";
        string mode = db.SampleSize is int n ? $" --demo {n}" : db.Mock ? " --demo" : "";
        string flags = " --json" + mode;
        OtherClients.Text = $"표준 입출력(stdio) 서버 실행 파일 · {App.CliPath}\n실행 인수 · --mcp" +
            mode + "\n다른 클라이언트의 자동 등록과 연결은 검증하지 않았습니다.";
        Commands.Text = $"{command} list{flags}";
        var lines = new List<string> { "## DK-VM-Manager 사용", "" };
        if (profile.Ai.HasFlag(Access.Read) && Data.IsId(profile.Id))
        {
            Commands.Text += $"\n{command} status --vm {profile.Id}{flags}";
            lines.Add($"- 현재 프로젝트를 유지하고 dk_vm_manager의 vm_list로 허용된 VM을 확인한다. VM ID {profile.Id}가 없으면 중단한다.");
            lines.Add("- vm_status 결과와 마지막 검사 시각을 확인한다. 미확인 상태에서 작업을 시작하지 않는다.");
            var tools = Tools(profile.Ai);
            if (profile.Development?.Enabled == true)
            {
                Commands.Text += $"\n{command} session{flags}\n{command} prepare{flags}";
                lines.Add("- vm_session에서 진행 중인 작업이 없음을 확인하고 표시된 전송함에 이번 빌드만 별도 폴더로 준비한다.");
                lines.Add("- vm_test로 전송함 기준 상대경로를 지정한다. 실행 파일이 여러 개면 application에 대상 파일을 지정한다.");
                lines.Add("- 창과 캡처를 확인한다. 실행 여부가 불확실하면 다시 실행하지 않는다. leaseId를 받았으면 성공 여부와 관계없이 마칠 때 vm_finish를 호출한다.");
            }
            else if (tools.Contains("vm_acquire"))
            {
                lines.Add("- 작업 전 vm_acquire로 사용권을 얻고 발급된 leaseId와 runId를 사용한다. 필요하면 vm_renew로 연장하고 작업 종료 시 vm_release로 반환한다.");
                if (tools.Contains("vm_collect_logs"))
                    lines.Add("- 이전 전송의 영수증은 등록한 프로젝트 이름과 기존 runId를 vm_acquire에 함께 지정하고 vm_collect_logs로 확인한다.");
                lines.Add("- VM 권한과 현재 서버에서 함께 허용한 작업만 수행한다. 실행 결과가 불명확하면 다시 실행하지 않는다.");
            }
        }
        else lines.Add("- 이 VM의 AI 접근은 차단되어 있다. 사용자가 관리 화면에서 허용하기 전에는 VM 작업을 수행하지 않는다.");
        lines.Add("- 호스트 GUI와 입력 장치, 클립보드는 조작하지 않는다. 인증 정보나 민감한 명령줄은 기록하지 않는다.");
        lines.Add("- MCP 도구가 보이지 않으면 등록 상태를 보고한다. 사용자 설정이나 기존 AGENTS.md를 자동으로 변경하지 않는다.");
        Instructions.Text = string.Join(Environment.NewLine, lines);
    }

    void CopyClick(object sender, RoutedEventArgs e)
    {
        if (db.Mock || profile == null) return;
        try
        {
            Clipboard.SetText(sender == CopyCommands ? Commands.Text : Instructions.Text);
            Feedback.Text = sender == CopyCommands ? "PowerShell 명령을 복사했습니다." : "인계 지시문을 복사했습니다.";
        }
        catch { Feedback.Text = "클립보드에 복사하지 못했습니다. 잠시 후 다시 시도하세요."; }
    }

    void ExportClick(object sender, RoutedEventArgs e)
    {
        if (db.Mock || profile == null) return;
        try
        {
            var picker = new SaveFileDialog
            {
                Title = "인계 지시문을 새 Markdown 파일로 저장",
                FileName = "DK-VM-Manager-인계.md", Filter = "Markdown (*.md)|*.md",
                DefaultExt = ".md", AddExtension = true, DereferenceLinks = false
            };
            if (picker.ShowDialog(this) != true) return;
            var target = LocalTarget(picker.FileName);
            if (!target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                throw new VmException("INVALID_PATH");
            using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(Instructions.Text);
            Feedback.Text = "인계 지시문을 새 Markdown 파일로 저장했습니다.";
        }
        catch { Feedback.Text = "저장하지 못했습니다. 쓰기 가능한 로컬 폴더와 사용하지 않은 .md 파일 이름을 선택하세요."; }
    }
}
