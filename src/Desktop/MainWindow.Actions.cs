using System.IO;
using System.Windows;

namespace DK.Vm.Desktop;

public partial class MainWindow
{
    Catalog Db => App.Database;
    private string LayoutDirectory => Db.Root;
    private string mcpStatus = "MCP 미확인";
    private int loadingGeneration;
    private bool closePending;
    private readonly CancellationTokenSource inventoryLifetime = new();
    private string[]? runningPaths;
    private readonly JobQueue queue = new();
    private readonly Dictionary<string, CancellationTokenSource> pending = [];

    void Status(string message) => Report((Db.Mock ? "모의 환경 · " : "") + message, pending.Count, mcpStatus);

    void CancelPending(string id, CancellationTokenSource expected)
    {
        if (closePending) return;
        // A menu opened for an earlier job must never cancel its replacement.
        if (!pending.TryGetValue(id, out var current) || !ReferenceEquals(current, expected) || current.IsCancellationRequested)
        {
            Status("해당 작업이 끝났거나 이미 취소를 요청했습니다.");
            return;
        }
        current.Cancel();
        UpdateCancelButton();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public async void LoadProfiles(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadProfiles;
        if (Db.Mock) Title += " · 모의 환경";
        Closed += (_, _) => { progressTimer.Stop(); inventoryLifetime.Cancel(); inventoryLifetime.Dispose(); };
        Closing += (_, args) =>
        {
            if (pending.Count == 0) return;
            args.Cancel = true;
            closePending = true;
            Status("진행 중인 작업을 정리한 후 창을 닫습니다.");
            foreach (var cts in pending.Values.ToArray()) cts.Cancel();
        };
        try
        {
            await Task.Run(() => { if (Db.Mock) Db.Seed(App.SampleCount); });
            await ReloadAsync(new Development(Db).Default?.Id);
            progressTimer.Tick += async (_, _) => await ReadProgressAsync();
            progressTimer.Start();
            if (Db.Mock || _rows.Count == 0 || !File.Exists(Data.Tool))
                Status(Db.Mock ? "실제 VM과 연결하지 않습니다." :
                !File.Exists(Data.Tool) ? Messages.Describe("TOOL_MISSING") : "준비 · 마지막 검사 결과를 표시합니다.");
            else await RefreshRunning();
        }
        catch (Exception ex) { ShowProblem("목록 열기", Messages.Code(ex)); }
    }

    async Task ReloadAsync(string? select = null)
    {
        int generation = ++loadingGeneration;
        var profiles = await Task.Run(Db.All);
        if (generation == loadingGeneration) SetProfiles(runningPaths == null ? profiles : Catalog.Merge(profiles, runningPaths), select);
    }

    async Task RefreshRunning()
    {
        if (Db.Mock || _rows.Count == 0 || pending.Count != 0 || !IsVisible) return;
        var version = loadingGeneration;
        try
        {
            var paths = await Bridge.Running(inventoryLifetime.Token);
            if (version != loadingGeneration || !IsVisible || pending.Count != 0) return;
            runningPaths = paths;
            await ReloadAsync();
            Status("실행 목록과 대조했습니다. 인증과 세션 상태는 연결 검사로 확인하세요.");
        }
        catch (Exception ex)
        {
            if (IsVisible && version == loadingGeneration && pending.Count == 0)
                Status($"저장된 상태를 표시합니다. 실행 목록 조회 실패 · {Messages.Describe(Messages.Code(ex))}");
        }
    }

    void ShowProblem(string operation, string code)
    {
        var text = Messages.Describe(code);
        Status($"{operation} · {text} ({code})");
        if (!closePending && code != "CANCELLED" && IsVisible)
            MessageBox.Show(this, text + "\n\n오류 코드  " + code, operation, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    async Task ExecuteAsync(string action, Profile? selected)
    {
        try
        {
            if (closePending) return;
            switch (action)
            {
                case "ai":
                    var ai = new AiDialog(Db, selected, TestMcpAsync) { Owner = this };
                    ai.ShowDialog();
                    mcpStatus = ai.ConnectionStatus;
                    await ReloadAsync();
                    Status("AI 접근 설정을 확인했습니다.");
                    return;
                case "projectVm": ChooseProjectVm(); return;
                case "settings": Forms.Settings(this, LayoutDirectory); return;
                case "help":
                    MessageBox.Show(this, "파일 메뉴에서 가상 머신을 등록하거나 기존 CodexVM 설정을 가져오세요.\n" +
                        "개발 설정에서 기본 VM, Codex 연동과 자동 시작을 설정하세요.\n" +
                        "빠른 실행을 누르거나 EXE, ZIP 또는 빌드 폴더를 VM에 끌어 놓으세요.\n" +
                        "화면 보기에서 자동 갱신, 비교, PNG 저장과 전체 화면(F11)을 사용할 수 있습니다.\n" +
                        "이전 작업이 남아 있으면 작업 기록에서 게스트 상태를 확인하고 복구하세요.\n\n" +
                        "Ctrl+F로 이름, 운영체제, 그룹, 프로젝트, 태그를 검색할 수 있습니다.\n" +
                        "F5 새로 고침    Enter 상세 보기    F2 이름 변경\n" +
                        "Delete 등록 해제    Esc 검색·필터·상세 탭 초기화\n" +
                        "기본 목록에서 Esc는 선택한 VM의 작업만 취소합니다.\n" +
                        "상태 표시줄에서 다른 VM의 작업도 선택해 취소할 수 있습니다.\n\n" +
                        "인증된 vmrun 실행 중 Windows의 프로세스 정보에 인증 인수가 일시적으로 보일 수 있습니다.",
                        "DK-VM-Manager 도움말");
                    return;
                case "cancel":
                    if (selected != null && pending.TryGetValue(selected.Id, out var task)) CancelPending(selected.Id, task);
                    else Status("선택한 VM에 취소 가능한 작업이 없습니다.");
                    return;
                case "add": case "import": case "edit":
                    if (action == "edit" && selected == null) return;
                    var before = action == "edit" ? selected : null;
                    var dialog = new ProfileDialog(before, action == "import", Db.Mock,
                        CheckDraftAsync)
                    {
                        Owner = this,
                        Persist = draft => Db.Save(draft, before == null, before)
                    };
                    if (dialog.ShowDialog() == true)
                    {
                        var profile = dialog.Result;
                        await ReloadAsync(profile.Id);
                        Status(before == null ? "가상 머신을 등록했습니다." : "속성을 저장했습니다.");
                    }
                    return;
                case "refresh":
                    await ReloadAsync();
                    if (Db.Mock || _rows.Count == 0) Status("저장 목록을 새로 고쳤습니다.");
                    else if (pending.Count == 0) await RefreshRunning();
                    return;
            }
            if (selected == null) { Status("가상 머신을 선택하세요."); return; }
            var p = Db.Get(selected.Id);
            if (!p.SameTarget(selected)) throw new VmException("STALE");
            switch (action)
            {
                case "development":
                    var setup = new DevelopmentDialog(Db, p) { Owner = this };
                    setup.ShowDialog();
                    if (setup.SavedId != null)
                    {
                        await ReloadAsync(setup.SavedId);
                        Status(setup.Registered ? "개발 설정과 사용자 등록을 저장했습니다. 새 Codex 연결에서 도구를 확인하세요."
                            : "개발 설정을 저장했습니다.");
                    }
                    break;
                case "preview":
                    new ScreenViewer(this, Db, p, initial: CaptureImage.Source as System.Windows.Media.Imaging.BitmapSource,
                        stamp: CaptureTime.Text).ShowDialog();
                    break;
                case "quick": case "launch" when p.Projects.Length == 0 && Available("quick"):
                    await QuickAsync(p);
                    break;
                case "start": case "stop": case "suspend": case "observe": case "prepare":
                    await DevelopmentAsync(p, new(action, p.Id));
                    break;
                case "prune":
                    await PruneDevelopmentAsync(p);
                    break;
                case "favorite":
                    Db.Save(p with { Favorite = !p.Favorite }, false, p);
                    await ReloadAsync(p.Id);
                    break;
                case "rename":
                    if (Forms.Rename(this, p.Name) is { } name)
                    {
                        Db.Save(p with { Name = name }, false, p);
                        await ReloadAsync(p.Id);
                    }
                    break;
                case "remove":
                    if (pending.ContainsKey(p.Id)) throw new VmException("BUSY");
                    Db.Remove(p.Id);
                    await ReloadAsync();
                    Status("등록을 해제했습니다. 실제 VM 파일은 유지됩니다.");
                    break;
                case "history":
                    new HistoryDialog(Db, p) { Owner = this }.ShowDialog();
                    await ReloadAsync();
                    break;
                case "capture": case "snapshots": case "deploy": case "launch": case "collect":
                    await WorkAsync(p, action);
                    break;
                case "check":
                    await CheckAsync(p);
                    break;
                default: Status(Messages.Describe("UNSUPPORTED")); break;
            }
        }
        catch (Exception ex) { ShowProblem("가상 머신 관리", Messages.Code(ex)); }
        finally { if (closePending && pending.Count == 0 && IsVisible) await Dispatcher.InvokeAsync(Close); }
    }

    async Task<VmState> CheckDraftAsync(Profile draft, CancellationToken ct)
    {
        using var guard = new LeaseGuard(Db, draft);
        if (guard.Current != null) throw new VmException("BUSY");
        return await Bridge.Check(draft, Db.Mock, ct);
    }

    async Task CheckAsync(Profile p)
    {
        using var cts = new CancellationTokenSource();
        if (!pending.TryAdd(p.Id, cts)) throw new VmException("BUSY");
        Status($"{p.Name} · 연결 확인 중");
        VmState result;
        try
        {
            var request = queue.Run(p.Id, token => new Operations(Db).Invoke(new("check", p.Id, Expected: p), Caller.Desktop, token), cts.Token);
            if (queue.Waiting > 0) Status($"{p.Name} · 작업 대기 중 ({queue.Waiting}건)");
            var reply = await request;
            result = reply.Evidence as VmState ?? throw new VmException(reply.Code);
            runningPaths = null;
            await ReloadAsync(p.Id);
        }
        finally { pending.Remove(p.Id); }
        if (result.Code == "OK") Status($"{p.Name} · 게스트 연결 확인");
        else ShowProblem("연결 테스트", result.Code);
    }
}
