using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

public partial class MainWindow
{
    void ChooseProjectVm()
    {
        var profiles = Db.All();
        var builds = new List<Project>();
        foreach (var item in profiles.SelectMany(p => p.Projects).OrderBy(p => p.Name))
            if (!builds.Any(b => ProjectDefaults.Same(b, item))) builds.Add(item);
        if (builds.Count == 0)
        {
            Status("VM 속성의 프로젝트 탭에서 전송할 산출물 폴더를 먼저 등록하세요.");
            return;
        }
        var defaults = new ProjectDefaults(Db);
        var panel = new StackPanel();
        var dialog = Forms.Dialog(this, "프로젝트별 기본 VM", panel, 600);
        var projectBox = new ComboBox();
        var vmBox = new ComboBox { DisplayMemberPath = nameof(Profile.Name) };
        AutomationProperties.SetAutomationId(projectBox, "DefaultProject");
        AutomationProperties.SetAutomationId(vmBox, "DefaultVM");
        panel.Children.Add(new Label { Content = "프로젝트와 산출물 폴더(_P)", Target = projectBox });
        foreach (var build in builds)
        {
            string text = $"{build.Name}  ·  {build.Folder}";
            projectBox.Items.Add(new TextBlock { Text = text, ToolTip = text, MaxWidth = 505, TextTrimming = TextTrimming.CharacterEllipsis });
        }
        panel.Children.Add(projectBox);
        var state = Forms.Note("");
        panel.Children.Add(state);
        panel.Children.Add(new Label { Content = "등록된 가상 머신(_V)", Target = vmBox });
        panel.Children.Add(vmBox);
        var location = Forms.Note("");
        panel.Children.Add(location);
        panel.Children.Add(Forms.Note("같은 프로젝트 이름과 산출물 폴더를 등록한 VM만 선택할 수 있습니다. AI 권한과 전원 상태는 바뀌지 않습니다."));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(buttons);
        Project Current() => builds[projectBox.SelectedIndex];
        void Save(bool clear)
        {
            if (vmBox.SelectedItem is not Profile p) return;
            try
            {
                defaults.Set(Current(), clear ? null : p);
                if (!clear)
                {
                    _updating = true;
                    try { ClearFilters(); _preferredId = p.Id; UpdateView(p.Id, false); }
                    finally { _updating = false; }
                }
                Status(clear ? $"{Current().Name} · 기본 VM 지정을 해제했습니다." : $"{Current().Name} · {p.Name}을 기본 VM으로 선택했습니다.");
                dialog.DialogResult = true;
            }
            catch (Exception ex) { state.Text = Messages.Describe(Messages.Code(ex)); }
        }
        var choose = Forms.Button("기본 VM으로 열기", (_, _) => Save(false));
        choose.IsDefault = true;
        var clear = Forms.Button("지정 해제", (_, _) => Save(true));
        var close = Forms.Button("닫기", (_, _) => dialog.Close());
        close.IsCancel = true;
        buttons.Children.Add(choose);
        buttons.Children.Add(clear);
        buttons.Children.Add(close);
        vmBox.SelectionChanged += (_, _) =>
        {
            location.Text = (vmBox.SelectedItem as Profile)?.Vmx ?? "";
            choose.IsEnabled = vmBox.SelectedItem != null;
        };
        projectBox.SelectionChanged += (_, _) =>
        {
            try
            {
                var project = Current();
                var saved = defaults.Resolve(project);
                var targets = profiles.Where(p => p.Projects.Any(item => ProjectDefaults.Same(item, project))).ToList();
                vmBox.ItemsSource = targets;
                vmBox.SelectedItem = targets.FirstOrDefault(p => p.Id == (saved?.Id ?? Selected?.Id)) ?? targets[0];
                clear.IsEnabled = saved != null;
                state.Text = saved == null ? "기본 VM 미지정" : "현재 기본 VM  " + saved.Name;
            }
            catch (Exception ex)
            {
                vmBox.ItemsSource = null;
                choose.IsEnabled = clear.IsEnabled = false;
                state.Text = Messages.Describe(Messages.Code(ex));
            }
        };
        projectBox.SelectedIndex = Math.Max(0, builds.FindIndex(x => Selected?.Projects.Any(p => ProjectDefaults.Same(p, x)) == true));
        dialog.ShowDialog();
    }
}
