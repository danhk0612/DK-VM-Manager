using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

public partial class ProfileDialog : Window
{
    readonly Profile original;
    readonly bool editing, mock;
    readonly Func<Profile, CancellationToken, Task<VmState>> check;
    readonly ObservableCollection<ProjectRow> projects = [];
    VmState state;
    CancellationTokenSource? operation;
    string temporaryId = "";
    bool initialised, credentialsChanged, closeRequested;

    public Profile Result { get; private set; }
    public Action<Profile>? Persist { get; set; }

    public ProfileDialog(Profile? existing, bool import, bool mock, Func<Profile, CancellationToken, Task<VmState>> check)
    {
        this.mock = mock;
        this.check = check;
        editing = existing != null;
        original = existing ?? (import
            ? mock ? new Profile { Name = "CodexVM (모의)", Vmx = @"D:\Demo\CodexVM.vmx",
                GuestRoot = @"C:\Demo\CodexVM", Encrypted = true, FromCodex = true } : Legacy.Load()
            : new Profile { Name = mock ? "신규 테스트 VM" : "", Vmx = mock ? @"D:\Demo\신규 테스트 VM.vmx" : "",
                GuestRoot = @"C:\DK-VM-Manager" });
        Result = original;
        state = original.State;
        InitializeComponent();
        Title = (editing ? $"{original.Name} 속성" : import ? "CodexVM 가져오기" : "가상 머신 등록")
            + (mock ? " — 모의 환경" : "");
        bool available = mock || File.Exists(Data.Tool);
        ToolStatus.Text = mock ? "모의 환경입니다. 실제 파일과 인증 정보에 접근하지 않습니다."
            : available ? "VMware Workstation 도구(vmrun.exe)를 확인했습니다."
            : "기본 설치 경로에 vmrun.exe가 없습니다. 등록은 가능하지만 검사하려면 VMware Workstation이 필요합니다.";
        if (original.FromCodex) ToolStatus.Text += " 기존 CodexVM 경로는 읽기 전용입니다.";
        Test.IsEnabled = available;
        Discover.IsEnabled = available;
        TestInfo.Text = mock ? "모의 데이터로 연결 과정을 확인합니다."
            : !available ? "VMware Workstation 설치 경로를 확인한 뒤 다시 시도하세요."
            : "검사는 선택 사항입니다. 검사 중 vmrun의 인증 인수가 로컬 프로세스 목록에 노출될 수 있습니다.";
        AiInfo.Text = original.Ai == Access.None
            ? "등록 후 ‘개발 설정’에서 Codex 연동을 한 번에 허용하거나 고급 AI 설정으로 개별 기능을 선택하세요."
            : $"기존 AI 권한 · {new VmRow(original).Allowed}\n{AccessWarning}";
        VmName.Text = original.Name;
        VmPath.Text = original.Vmx;
        GroupName.Text = original.Group;
        Favorite.IsChecked = original.Favorite;
        Tags.Text = string.Join(", ", original.Tags);
        GuestRoot.Text = original.GuestRoot;
        Encrypted.IsChecked = original.Encrypted;
        VmPath.IsReadOnly = GuestRoot.IsReadOnly = original.FromCodex;
        VmPickers.Visibility = VisibleIf(!original.FromCodex);
        Encrypted.IsEnabled = !original.FromCodex;
        NewCredentials.Visibility = VisibleIf(!original.FromCodex && !mock);
        if (mock)
        {
            BrowseVm.Visibility = FindOutput.Visibility = FindApp.Visibility = Visibility.Collapsed;
            Scan.Content = "모의 목록";
        }
        VmPath.TextChanged += CredentialsEdited;
        GuestRoot.TextChanged += (_, _) => state = new();
        GuestUser.TextChanged += CredentialsEdited;
        GuestSecret.PasswordChanged += CredentialsEdited;
        VmSecret.PasswordChanged += CredentialsEdited;
        Encrypted.Checked += CredentialsEdited;
        Encrypted.Unchecked += CredentialsEdited;
        NewCredentials.Checked += CredentialsEdited;
        NewCredentials.Unchecked += CredentialsEdited;
        UpdateAuthentication();
        foreach (var p in original.Projects) projects.Add(new ProjectRow(p));
        ProjectList.ItemsSource = projects;
        ProjectList.SelectedIndex = projects.Count > 0 ? 0 : -1;
        UpdateProjectEditor();
        // Establish the first page before computing which subsequent steps are enabled.
        Pages.SelectedItem = Machine;
        initialised = true;
        RefreshPage();
    }

    static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    void DialogLoaded(object sender, RoutedEventArgs e)
    {
        if (VmPath.Text.Length == 0) VmPath.Focus();
        else { VmName.Focus(); VmName.SelectAll(); }
    }

    void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initialised && e.OriginalSource == Pages) RefreshPage();
    }

    void RefreshPage()
    {
        int page = Pages.SelectedIndex;
        for (int i = 0; i < Pages.Items.Count; i++)
            ((TabItem)Pages.Items[i]).IsEnabled = editing || i <= page;
        StepNumber.Text = editing ? "" : $"{page + 1} / {Pages.Items.Count}";
        Heading.Text = page switch
        {
            0 => original.FromCodex ? "기존 CodexVM 설정" : "가상 머신 선택 및 표시 정보",
            1 => "게스트 연결 설정",
            2 => "프로젝트 등록 (선택 사항)",
            _ => "연결 상태 및 AI 접근 권한"
        };
        Back.Visibility = VisibleIf(!editing);
        Back.IsEnabled = page > 0;
        Next.Content = editing ? "저장(_S)" : Review.IsSelected ? "등록(_S)" : "다음(_N)";
        Feedback.Text = original.Ai != Access.None ? AccessWarning : "";
        if (Review.IsSelected)
        {
            Summary.Text = $"{VmName.Text.Trim()} · 프로젝트 {projects.Count}개";
            DisplayState();
        }
    }

    string AccessWarning => original.Development?.Enabled == true
        ? "VM 경로나 인증을 변경하면 개발 모드와 AI 접근이 해제됩니다."
        : "경로, 인증 또는 프로젝트 변경 시 AI 접근 권한이 해제됩니다.";

    void BackClick(object sender, RoutedEventArgs e) => Pages.SelectedIndex--;

    void NextClick(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        bool finish = editing || Review.IsSelected;
        if (!TryDraft(finish ? 3 : Pages.SelectedIndex, out Profile draft)) return;
        if (finish)
        {
            try { Persist?.Invoke(draft); }
            catch (Exception ex)
            {
                Feedback.Text = ex is VmException error ? error.Code switch
                {
                    "DUPLICATE" => "이미 등록된 VMX 파일입니다. 해당 VM의 속성을 열거나 다른 파일을 선택하세요.",
                    "STALE" => "등록 상태가 변경되었습니다. 목록을 새로 고친 뒤 다시 시도하세요.",
                    "INVALID_PROJECT" => "프로젝트 이름, 허용 폴더와 실행 파일 경로를 확인하세요.",
                    "BUSY" => "등록 목록을 다른 작업에서 사용하고 있습니다. 잠시 후 다시 저장하세요.",
                    "CONFIG_MISSING" or "CONFIG_MISMATCH" or "VMX_MISSING" => Reason(error.Code),
                    _ => "등록 정보를 저장하지 못했습니다. 경로와 설정을 확인하세요."
                } : "등록 정보를 저장하지 못했습니다. 저장 권한을 확인하세요.";
                try { DiscardTemporary(); }
                catch { Feedback.Text += " 임시 인증 정보 정리도 실패했습니다."; }
                return;
            }
            Result = draft;
            DialogResult = true;
            return;
        }
        var next = (TabItem)Pages.Items[Pages.SelectedIndex + 1];
        next.IsEnabled = true;
        next.IsSelected = true;
        next.Focus();
    }

    void CredentialsEdited(object sender, RoutedEventArgs e)
    {
        credentialsChanged = true;
        state = new();
        if (sender == VmPath)
        {
            // Never send a password entered for one VM to a newly selected VM.
            NewCredentials.IsChecked = false;
            VmSecret.Clear();
            GuestSecret.Clear();
        }
        UpdateAuthentication();
    }

    bool SameTarget => original.Encrypted == Encrypted.IsChecked &&
        original.Vmx.Equals(VmPath.Text.Trim(), StringComparison.OrdinalIgnoreCase);

    void UpdateAuthentication()
    {
        CredentialInfo.Text = mock ? "모의 연결에는 실제 계정이나 암호가 필요하지 않습니다."
            : original.FromCodex ? "기존 CodexVM 인증 정보와 작업 경로를 그대로 사용합니다. 원본 설정은 변경되지 않습니다."
            : original.CredentialId == "" ? "인증 없이 목록에만 등록해도 됩니다. 암호화된 VM은 연결할 때 VM 암호도 필요합니다."
            : SameTarget ? "저장된 인증 정보를 사용합니다. 변경할 때만 새 정보를 입력하세요."
            : "VMX 경로나 암호화 설정이 바뀌어 기존 인증은 사용하지 않습니다. 새 인증 없이 등록할 수 있습니다.";
        CredentialFields.Visibility = VisibleIf(!mock && !original.FromCodex && NewCredentials.IsChecked == true);
        VmSecretLabel.Visibility = VmSecret.Visibility = VisibleIf(Encrypted.IsChecked == true);
    }

    bool Invalid(TabItem page, Control field, string reason)
    {
        page.IsEnabled = true;
        page.IsSelected = true;
        Feedback.Text = reason;
        field.Focus();
        field.BringIntoView();
        return false;
    }

    string Local(string input)
    {
        string path = LocalPath.Check(input.Trim());
        if (mock) return path;
        if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new VmException("INVALID_PATH");
        return LocalPath.Plain(path);
    }

    // Validate each page in place. Only a manual check or the final submit may stage credentials.
    bool TryDraft(int through, out Profile draft)
    {
        draft = original;
        string path;
        try
        {
            path = Local(VmPath.Text);
            if (!path.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) ||
                (!mock && (!editing || !SameTarget) && !File.Exists(path)))
                return Invalid(Machine, VmPath, "사용할 가상 머신의 .vmx 파일을 선택하세요.");
        }
        catch { return Invalid(Machine, VmPath, "링크를 거치지 않는 로컬 VMX 파일 경로를 확인하세요."); }
        if (!editing && string.IsNullOrWhiteSpace(VmName.Text)) VmName.Text = Path.GetFileNameWithoutExtension(path);
        string name = VmName.Text.Trim();
        if (name.Length is 0 or > 200 || name.Any(char.IsControl))
            return Invalid(Machine, VmName, "표시 이름을 1~200자로 입력하세요.");
        if (through == 0) return true;

        string guest = GuestRoot.Text.Trim();
        try
        {
            // This path is on the guest. Do not inspect a similarly named host directory.
            if (guest.Length > 0 && (guest = LocalPath.Check(guest)).Length <= 3) throw new VmException("INVALID_PATH");
        }
        catch { return Invalid(Authentication, GuestRoot, @"게스트 내부의 전용 폴더를 입력하세요. 예) C:\DK-VM-Manager"); }
        bool fresh = !mock && !original.FromCodex && NewCredentials.IsChecked == true;
        bool encrypted = Encrypted.IsChecked == true;
        using var login = fresh ? GuestSecret.SecurePassword : null;
        using var secret = fresh && encrypted ? VmSecret.SecurePassword : null;
        string user = GuestUser.Text.Trim();
        if (fresh)
        {
            if (secret is { Length: 0 }) return Invalid(Authentication, VmSecret, "VM 암호를 입력하세요.");
            if (user.Length == 0 || user.Any(char.IsControl)) return Invalid(Authentication, GuestUser, "게스트 계정을 입력하세요.");
            if (login is { Length: 0 }) return Invalid(Authentication, GuestSecret, "게스트 암호를 입력하세요.");
        }
        if (through == 1) return true;
        if (!TryProjects(out Project[] allowed)) return false;
        if (through == 2) return true;

        try
        {
            if (!fresh || credentialsChanged) DiscardTemporary();
            if (fresh && temporaryId == "")
            {
                temporaryId = Credentials.Save(user, login!, secret);
                credentialsChanged = false;
            }
        }
        catch { return Invalid(Authentication, GuestUser, "인증 정보를 저장할 수 없습니다. 현재 사용자 계정과 저장 권한을 확인하세요."); }

        draft = original with
        {
            Vmx = path, Name = name, GuestRoot = guest, Encrypted = encrypted, State = state,
            CredentialId = fresh ? temporaryId : SameTarget ? original.CredentialId : "",
            Group = GroupName.Text.Trim(), Favorite = Favorite.IsChecked == true,
            Tags = Tags.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            Projects = allowed
        };
        return true;
    }

    void DiscardTemporary()
    {
        if (temporaryId == "" || temporaryId == original.CredentialId) return;
        Credentials.Discard(temporaryId);
        temporaryId = "";
    }

    void DialogClosing(object? sender, CancelEventArgs e)
    {
        if (operation != null)
        {
            e.Cancel = true;
            closeRequested = true;
            operation.Cancel();
            return;
        }
        if (DialogResult != true)
        {
            try { DiscardTemporary(); }
            catch { MessageBox.Show(this, "임시 인증 정보를 삭제하지 못했습니다. 저장 권한을 확인하세요.", Title,
                MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        GuestSecret.Clear();
        VmSecret.Clear();
    }

    async void DiscoverClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || original.FromCodex) return;
        await Run("실행 중인 가상 머신을 찾고 있습니다.", async token =>
        {
            string[] paths = mock ? [@"D:\Demo\실행 중 #1.vmx"] : await Bridge.Running(token);
            ShowFiles(paths);
            if (paths.Length == 0) Feedback.Text = "실행 목록이 비어 있습니다. VMX 파일이나 폴더를 선택할 수도 있습니다.";
        });
    }

    void BrowseVmClick(object sender, RoutedEventArgs e)
    {
        if (mock || original.FromCodex) return;
        var picker = new OpenFileDialog { Title = "가상 머신 선택", Filter = "VMware 가상 머신 (*.vmx)|*.vmx",
            CheckFileExists = true, DereferenceLinks = false };
        try
        {
            if (picker.ShowDialog(this) == true) UseVm(Local(picker.FileName));
        }
        catch { Feedback.Text = "로컬 드라이브의 VMX 파일을 선택하세요. 링크는 사용할 수 없습니다."; }
    }

    void SelectVm(object sender, SelectionChangedEventArgs e)
    {
        if (Found.SelectedItem is string path && !original.FromCodex) UseVm(path);
    }

    void UseVm(string path)
    {
        if (string.IsNullOrWhiteSpace(VmName.Text) || VmName.Text == Path.GetFileNameWithoutExtension(VmPath.Text))
            VmName.Text = Path.GetFileNameWithoutExtension(path);
        VmPath.Text = path;
        Feedback.Text = "";
        if (!mock && !original.FromCodex)
        {
            Encrypted.IsChecked = original.Vmx.Equals(path, StringComparison.OrdinalIgnoreCase) && original.Encrypted;
            if (SameTarget) { UpdateAuthentication(); return; }
            try
            {
                using var file = new FileStream(LocalPath.Plain(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var prefix = new byte[Math.Min(65536, file.Length)];
                int len = file.Read(prefix);
                bool marker = System.Text.Encoding.ASCII.GetString(prefix, 0, len).Split('\n')
                    .Any(line => line.TrimStart().StartsWith("encryption.", StringComparison.OrdinalIgnoreCase));
                if (marker)
                {
                    Encrypted.IsChecked = true;
                    Feedback.Text = "암호화 관련 항목을 찾았습니다. 다음 단계에서 암호화 여부를 확인하세요.";
                }
                else Feedback.Text = "다음 단계에서 암호화 여부를 확인하세요.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VmException)
            {
                Feedback.Text = "암호화 설정을 확인할 수 없습니다. 파일 접근 권한과 암호화 여부를 확인하세요.";
            }
            finally { UpdateAuthentication(); }
        }
    }

    async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (original.FromCodex || operation != null) return;
        if (mock)
        {
            ShowFiles([@"D:\Demo\신규 테스트 VM.vmx", @"D:\Demo\한국어 시험 #2.vmx"]);
            return;
        }
        string root;
        try
        {
            var picker = new OpenFolderDialog { Title = "하위 폴더까지 검색할 폴더 선택", DereferenceLinks = false };
            if (picker.ShowDialog(this) != true) return;
            root = Local(picker.FolderName);
        }
        catch { Feedback.Text = "링크를 거치지 않는 로컬 폴더를 선택하세요."; return; }
        await Run("선택한 폴더에서 VMX 파일을 찾고 있습니다.", async token =>
        {
            var paths = await Task.Run(() => FindMachines(root, token), token);
            token.ThrowIfCancellationRequested();
            ShowFiles(paths);
        });
    }

    static string[] FindMachines(string root, CancellationToken token)
    {
        var files = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        var options = new EnumerationOptions { IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                LocalPath.Plain(folder.FullName);
                foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo subfolder) pending.Push(subfolder);
                    else if (entry.Extension.Equals(".vmx", StringComparison.OrdinalIgnoreCase)) files.Add(entry.FullName);
                }
            }
            catch (Exception ex) when (folder.FullName != root && ex is IOException or UnauthorizedAccessException or VmException)
            {
                // The subtree may have moved, become a link or lost access since it was enumerated.
            }
        }
        files.Sort(StringComparer.CurrentCultureIgnoreCase);
        return files.ToArray();
    }

    void ShowFiles(string[] files)
    {
        Found.ItemsSource = files;
        Found.Visibility = VisibleIf(files.Length > 0);
        Feedback.Text = files.Length == 0 ? "읽을 수 있는 VMX 파일을 찾지 못했습니다."
            : $"VMX 파일 {files.Length}개를 찾았습니다. 등록할 파일을 선택하세요.";
    }

    async void TestClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || !TryDraft(3, out var candidate)) return;
        state = new();
        DisplayState();
        await Run("VMware Tools와 게스트 연결을 확인하고 있습니다.", async token =>
        {
            var result = await check(candidate, token);
            token.ThrowIfCancellationRequested();
            state = result;
            DisplayState();
            Feedback.Text = mock ? "모의 검사를 마쳤습니다." : "검사를 마쳤습니다. 각 항목의 상태를 확인하세요.";
        });
    }

    void DisplayState()
    {
        var row = new VmRow(original with { State = state });
        PowerState.Text = row.PowerText;
        ToolsState.Text = row.Tools;
        AuthState.Text = row.Guest;
        SessionState.Text = row.Session;
        Diagnosis.Text = state.Code switch
        {
            "OK" => $"게스트 연결 확인 · {row.Timestamp}",
            "TOOLS_READY" => "VMware Tools 실행을 확인했습니다. 게스트 인증은 별도 검사가 필요합니다.",
            "NOT_CHECKED" => "연결을 검사하지 않아도 저장할 수 있습니다.",
            "STOPPED" => "가상 머신을 시작한 후 다시 검사하세요.",
            "AUTH_FAILED" when original.FromCodex => "인증에 실패했습니다. 기존 CodexVM 인증 설정을 확인하세요.",
            _ => row.Issue ?? Reason(state.Code)
        };
        Test.Content = state.Code == "NOT_CHECKED" ? "연결 검사(_T)" : "다시 검사(_T)";
    }

    static string Reason(string code) => code switch
    {
        "BUSY" => "다른 작업에서 이 VM을 사용하고 있습니다. 작업이 끝난 뒤 다시 시도하세요.",
        "AUTH_REQUIRED" or "AUTH_MISSING" => "인증 및 경로 탭에서 게스트 인증 정보를 설정하세요.",
        "VMX_MISSING" => "VMX 파일을 찾지 못했습니다. 가상 머신의 위치를 확인하세요.",
        "TOOL_MISSING" => "VMware Workstation 설치 경로를 확인하세요.",
        "CONFIG_MISMATCH" or "CONFIG_MISSING" => "기존 CodexVM 설정과 등록 정보를 확인하세요.",
        "TIMEOUT" => "검사 시간이 초과되었습니다. VM과 VMware Tools 상태를 확인하세요.",
        "CANCELLED" => "작업을 취소했습니다.",
        _ => "연결을 확인하지 못했습니다. 대상 VM과 게스트 로그인 상태를 확인하세요."
    };

    async Task Run(string description, Func<CancellationToken, Task> work)
    {
        using var source = new CancellationTokenSource();
        operation = source;
        Feedback.Text = description;
        Pages.IsEnabled = Back.IsEnabled = Next.IsEnabled = CloseButton.IsEnabled = false;
        CloseButton.Visibility = Visibility.Collapsed;
        Stop.Visibility = Progress.Visibility = Visibility.Visible;
        Stop.Focus();
        try { await work(source.Token); }
        catch (OperationCanceledException) { Feedback.Text = Reason("CANCELLED"); }
        catch (VmException ex) { Feedback.Text = Reason(ex.Code); }
        catch { Feedback.Text = Machine.IsSelected ? "폴더를 검색하지 못했습니다. 경로와 읽기 권한을 확인하세요."
            : "연결 검사에 실패했습니다. 가상 머신과 인증 설정을 확인하세요."; }
        finally
        {
            operation = null;
            Pages.IsEnabled = Next.IsEnabled = CloseButton.IsEnabled = true;
            Back.IsEnabled = Pages.SelectedIndex > 0;
            CloseButton.Visibility = Visibility.Visible;
            Stop.Visibility = Progress.Visibility = Visibility.Collapsed;
            if (closeRequested) Close();
            else if (Review.IsSelected) Test.Focus();
            else if (Found.IsVisible) Found.Focus();
            else Scan.Focus();
        }
    }

    void StopClick(object sender, RoutedEventArgs e) => operation?.Cancel();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (operation != null && e.Key == Key.Escape)
        {
            operation.Cancel();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
