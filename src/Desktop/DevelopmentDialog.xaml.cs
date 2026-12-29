using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

public partial class DevelopmentDialog : Window
{
    readonly Catalog db;
    readonly Development dev;
    DevSettings saved;
    Profile? selected;
    CodexConfig? config;
    ConfigPreview? preview;
    bool loading, preserveAccess;

    public string? SavedId { get; private set; }
    public bool Registered { get; private set; }

    public DevelopmentDialog(Catalog database, Profile current)
    {
        db = database;
        dev = new Development(db);
        saved = dev.Settings;
        InitializeComponent();
        if (db.Mock) Title += " · 모의 환경";
        AutoStart.IsChecked = saved.AutoStart;
        StartHidden.IsChecked = saved.Background;
        StopAfter.IsChecked = saved.StopAfter;
        Days.Text = saved.KeepDays.ToString();
        Capacity.Text = saved.MaxMiB.ToString();
        Inbox.Text = dev.Inbox;
        var profiles = db.All();
        Machines.ItemsSource = profiles;
        Machines.SelectedItem = profiles.SingleOrDefault(p => p.Id == saved.VmId)
            ?? profiles.SingleOrDefault(p => p.Id == current.Id)
            ?? throw new VmException("STALE");
        LoadRegistration();
    }

    void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Machines.SelectedItem is not Profile p) return;
        loading = true;
        selected = p;
        Location.Text = p.Vmx;
        PreviousVm.Visibility = saved.VmId.Length > 0 && saved.VmId != p.Id ? Visibility.Visible : Visibility.Collapsed;
        PreviousVm.Text = "기본 VM을 바꿔도 이전 VM의 개별 권한은 유지됩니다. 해제하려면 그 VM의 고급 AI 설정을 여세요.";
        bool supported = db.Mock || p.FromCodex;
        AutoStart.IsEnabled = StartHidden.IsEnabled = StopAfter.IsEnabled = Allow.IsEnabled = supported;
        PowerHint.Text = supported ? "로그인이나 잠금 해제가 필요하면 작업을 멈추고 알려줍니다."
            : "전체 허용과 전원 제어는 CodexVM에서 가져온 VM에서만 지원합니다.";
        Allow.IsChecked = p.Id == saved.VmId && saved.Enabled;
        preserveAccess = Allow.IsChecked != true && p.Ai != Access.None;
        Register.IsChecked = false;
        loading = false;
        UpdateAccess();
    }

    void AccessChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        preserveAccess = false;
        UpdateAccess();
    }

    void UpdateAccess()
    {
        if (selected == null) return;
        AccessNote.Text = Allow.IsChecked == true
            ? "프로젝트를 등록하지 않고 전원 제어, 빌드 전송·실행, 전체 화면 캡처, 창 입력과 결과 조회를 허용합니다."
            : preserveAccess ? "기존 개별 권한을 유지합니다. 해제하려면 고급 AI 설정을 사용하세요."
            : "저장하면 이 VM의 AI 접근을 차단합니다. 관리 앱은 계속 사용할 수 있습니다.";
        Register.IsEnabled = Allow.IsChecked == true && preview?.CanApply == true;
        if (!Register.IsEnabled) Register.IsChecked = false;
    }

    void LoadRegistration()
    {
        preview = null;
        try
        {
            config = db.Mock
                ? CodexConfig.User(App.CliPath, db.Root, Path.Combine(db.Root, "DemoCodex"), demo: true)
                : CodexConfig.User(App.CliPath);
            preview = config.Preview(ConfigAction.Register, CodexConfig.DevelopmentTools);
            Registration.Text = (db.Mock ? "모의 설정 · " : "") + preview.Reason;
            Target.Text = db.Mock ? @"모의 설정 · DemoCodex\config.toml" : preview.Target;
            Changes.Text = db.Mock ? preview.Diff.Replace(App.CliPath.Replace(@"\", @"\\"), @"<앱 폴더>\\cli\\dkvm.exe") : preview.Diff;
        }
        catch (Exception ex) { Registration.Text = Messages.Describe(Messages.Code(ex)); }
        UpdateAccess();
    }

    void RegistrationChanged(object sender, RoutedEventArgs e)
    {
        bool apply = Register.IsChecked == true;
        Preview.Visibility = apply ? Visibility.Visible : Visibility.Collapsed;
        Save.Content = apply ? "저장 및 등록" : "저장";
    }

    void SaveClick(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (!int.TryParse(Days.Text, out int days) || days is < 1 or > 365 ||
            !int.TryParse(Capacity.Text, out int mb) || mb is < 1 or > 102400)
        {
            More.IsExpanded = true;
            Feedback.Text = "보관 기간은 1~365일, 한도는 1~102,400 MiB로 입력하세요.";
            (days is < 1 or > 365 ? Days : Capacity).Focus();
            return;
        }
        var next = new DevSettings(selected.Id, Allow.IsChecked == true, AutoStart.IsChecked == true,
            StartHidden.IsChecked == true, StopAfter.IsChecked == true, days, mb);
        bool register = Register.IsChecked == true;
        if (next.Enabled && (!saved.Enabled || saved.VmId != selected.Id || selected.Ai != Development.All))
        {
            string prompt = $"{selected.Name}\n{selected.Vmx}\n\n{AccessNote.Text}" +
                (register ? "\nWindows 사용자 설정에 미리 본 도구를 등록합니다." : "") + "\n\n적용할까요?";
            if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        bool savedThisTime = false;
        try
        {
            if (dev.Settings != saved) throw new VmException("STALE");
            dev.Save(selected, next, preserveAccess);
            saved = next;
            SavedId = selected.Id;
            savedThisTime = true;
            if (register)
            {
                if (config == null || preview is not { CanApply: true }) throw new VmException("STALE");
                config.Apply(preview, true);
                Registered = true;
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Feedback.Text = (savedThisTime ? "VM 설정은 저장했지만 Codex 등록이 실패했습니다. " : "") +
                Messages.Describe(Messages.Code(ex));
            if (!savedThisTime) return;
            // Retry against the saved VM only. A different target needs a fresh settings snapshot.
            Machines.IsEnabled = false;
            Cancel.Content = "닫기";
            Register.IsChecked = false;
            try { selected = db.Get(selected.Id); LoadRegistration(); }
            catch { Save.IsEnabled = false; }
        }
    }
}
