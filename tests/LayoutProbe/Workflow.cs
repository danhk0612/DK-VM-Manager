using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

// These probes drive only the controls in the separate test assembly, never the user's desktop.
internal static class Workflow
{
    internal sealed record Check(string Name, bool Passed);

    public static async Task<List<Check>> Exercise(IReadOnlyList<Profile> profiles)
    {
        List<Check> checks = [];
        void Verify(string name, bool passed) => checks.Add(new(name, passed));
        void Test(string name, Window window, Action body)
        {
            try { body(); }
            catch (Exception ex) { Verify(name + "." + ex.GetBaseException().GetType().Name, false); }
            finally { window.Close(); }
        }
        var main = new MainWindow();
        Test("main", main, () => main.Exercise(profiles, Verify));
        var registration = new ProfileDialog(null, false, true, (_, _) => throw new InvalidOperationException());
        Test("register", registration, () => registration.Exercise(Verify));
        var imported = new ProfileDialog(null, true, true, (_, _) => throw new InvalidOperationException());
        Test("import", imported, () => imported.Exercise(Verify));
        int requests = 0;
        async Task<string> SimulatedProbe(CancellationToken token)
        {
            if (++requests == 1) await Task.Delay(TimeSpan.FromSeconds(4), token);
            return "OK";
        }
        var permissions = new AiDialog(App.Database, profiles[0] with { Ai = Access.None }, SimulatedProbe);
        try
        {
            await permissions.Exercise(Verify);
            Verify("access.probe-count", requests == 2);
        }
        catch (Exception ex) { Verify("access." + ex.GetBaseException().GetType().Name, false); }
        finally { permissions.Close(); }
        var history = new HistoryDialog(App.Database, profiles[0]);
        Test("history", history, () => history.Exercise(Verify));
        var setup = new DevelopmentDialog(App.Database, profiles[0]);
        Test("development", setup, () => setup.Exercise(Verify));
        var quick = new QuickDialog(profiles[4], true, null);
        try { await quick.Exercise(Verify); }
        catch (Exception ex) { Verify("quick." + ex.GetBaseException().GetType().Name, false); }
        finally { quick.Close(); }
        try { await MainWindow.ExerciseSessionEnd(Verify); }
        catch (Exception ex) { Verify("session." + ex.GetBaseException().GetType().Name, false); }
        var viewer = ScreenViewer.ForProbe(profiles[0]);
        try { await viewer.Exercise(Verify); }
        catch (Exception ex) { Verify("viewer." + ex.GetBaseException().GetType().Name, false); }
        finally { viewer.Close(); }
        return checks;
    }
}

public partial class MainWindow
{
    internal static async Task ExerciseSessionEnd(Action<string, bool> verify)
    {
        async Task Check(string name, bool confirmed, bool cancelled, bool shouldStop)
        {
            var db = new Catalog(LocalPath.Below(App.Database.Root, "session-" + name), mock: true);
            db.Seed(2);
            var p = db.All().Single(x => x.State.Power == Power.Stopped);
            var dev = new Development(db);
            dev.Save(p, new(p.Id, StopAfter: true));
            var run = await dev.Execute(new("run", p.Id, App.CliPath), Caller.Desktop);
            var history = new History(db);
            bool started = run.Ok && history.Inspect(p) is { StopAfter: true };
            var end = await EndQuickSessionAsync(db, p, run, confirmed, new CancellationToken(cancelled));
            var actions = history.Read(p.Id).Where(x => x.RunId == run.RunId).Select(x => x.Action).ToArray();
            bool returned = end.Ok && history.Inspect(p) == null;
            verify("session." + name, started && returned && (shouldStop
                ? db.Get(p.Id).State.Power == Power.Stopped && actions.Contains("finish") && actions.Contains("cleanup")
                : db.Get(p.Id).State.Power == Power.Running && actions.Contains("release") &&
                    !actions.Contains("finish") && !actions.Contains("cleanup")));
        }
        await Check("dismissed", confirmed: false, cancelled: false, shouldStop: false);
        await Check("cancelled", confirmed: true, cancelled: true, shouldStop: false);
        await Check("confirmed", confirmed: true, cancelled: false, shouldStop: true);
    }

    internal void Exercise(IReadOnlyList<Profile> data, Action<string, bool> verify)
    {
        _skipLayoutSave = true;
        SetProfiles([]);
        verify("main.empty", Machines.Items.Count == 0 && RegisterControls.Visibility == Visibility.Visible);
        var statusCell = new TextBlock { Style = (Style)FindResource("Cell"), Text = "차단" };
        statusCell.Measure(new Size(80, 32));
        statusCell.Arrange(new Rect(0, 0, 80, 32));
        verify("main.suppress-repeat", RepeatsVisibleText(statusCell));
        statusCell.Text = "이전 버전 호환성 확인용 Windows 11 장기 지원 배포 사전 테스트 가상 머신";
        statusCell.Measure(new Size(80, 32));
        statusCell.Arrange(new Rect(0, 0, 80, 32));
        verify("main.keep-truncated-tip", statusCell.ToolTip as string == statusCell.Text && !RepeatsVisibleText(statusCell));
        statusCell.Text = "실행";
        statusCell.ToolTip = "실행 상태 및 연결 안내";
        verify("main.keep-extra-tip", !RepeatsVisibleText(statusCell));
        const string mcp = "로컬 MCP 통과 · Codex 미검증";
        Report("검사 완료", 0, mcp);
        var limit = McpStatus.MaxWidth;
        McpStatus.MaxWidth = double.PositiveInfinity;
        McpStatus.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        verify("main.mcp-status", McpStatus.Text == mcp && McpStatus.DesiredSize.Width - McpStatus.Margin.Left -
            McpStatus.Margin.Right <= limit);
        McpStatus.MaxWidth = limit;
        SetProfiles(data, data[2].Id);
        verify("main.selection", Selected?.Id == data[2].Id && Machines.Items.Count == 12);
        var selected = Machines.SelectedItem;
        SetProfiles(data.Select(p => p with { Recent = "검사" }).ToArray());
        verify("main.refresh", ReferenceEquals(selected, Machines.SelectedItem) && Selected?.Recent == "검사");
        Search.Text = "한글 및 공백";
        verify("main.korean", Machines.Items.Count == 1 && Selected?.Id == data[3].Id);
        verify("main.search-accessible-hint", Search.ToolTip == null && SearchHint.Visibility == Visibility.Collapsed &&
            AutomationProperties.GetHelpText(Search).Contains("Ctrl+F"));
        HandleEscape(repeat: true, tableFocused: false);
        verify("main.escape-search-repeat", Search.Text == "한글 및 공백" && Selected?.Id == data[3].Id);
        Search.Text = "없는 가상 머신 01";
        verify("main.no-match", Selected == null && ResetFilters.Visibility == Visibility.Visible);
        Search.Clear();
        verify("main.clear", Selected?.Id == data[2].Id);
        verify("main.search-hint-restored", Search.ToolTip == null && SearchHint.Visibility == Visibility.Visible &&
            SearchHint.Text.Contains("Ctrl+F") && AutomationProperties.GetHelpText(Search).Contains("프로젝트"));
        StateFilter.SelectedIndex = 2;
        verify("main.stopped", Machines.Items.Count == data.Count(p => p.State.Power == Power.Stopped));
        StateFilter.SelectedIndex = 0;
        _navigatorWidth = 320;
        SetNavigation(false, restoring: true);
        SetNavigation(true);
        verify("main.restore-collapsed-width", NavigatorColumn.Width.Value == 320);
        NavigatorColumn.Width = new GridLength(271);
        SetNavigation(false);
        verify("main.collapsed", NavigatorColumn.Width.Value == 0);
        SetNavigation(true);
        verify("main.expanded", NavigatorColumn.Width.Value == 271);
        verify("main.column-auto-width", SavedWidth(DataGridLength.Auto, 289) == 289 &&
            SavedWidth(DataGridLength.SizeToCells, 240) == 240 && SavedWidth(DataGridLength.SizeToHeader, 197) == 197);
        verify("main.column-fixed-star", SavedWidth(new DataGridLength(180), 123) == 180 &&
            SavedWidth(new DataGridLength(1.5, DataGridLengthUnitType.Star), 410) == 1.5);
        ExerciseCancellation(data, verify);
        SetProfiles(Samples.Create(500));
        verify("main.large", Machines.Items.Count == 500 && Selected?.Id == data[2].Id);
    }

    private void ExerciseCancellation(IReadOnlyList<Profile> data, Action<string, bool> verify)
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        try
        {
            DetailTabs.SelectedIndex = 0;
            pending.Add(data[0].Id, first);
            pending.Add(data[1].Id, second);
            Status("모의 작업");
            HandleEscape(repeat: false, tableFocused: true);
            verify("main.escape-idle", Selected?.Id == data[2].Id && !first.IsCancellationRequested && !second.IsCancellationRequested);
            var choices = BuildCancelMenu().Items.OfType<MenuItem>().ToList();
            verify("main.cancel-choices", CancelJob.IsEnabled && choices.Count == 2 &&
                data.Take(2).All(p => choices.Any(item => AutomationProperties.GetName(item).Contains(p.Name))));
            var item = choices.Single(c => ((TextBlock)c.Header).Text == data[0].Name);
            pending[data[0].Id] = replacement;
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            verify("main.cancel-stale", !replacement.IsCancellationRequested && !second.IsCancellationRequested);
            var refreshed = BuildCancelMenu().Items.OfType<MenuItem>().Single(c => ((TextBlock)c.Header).Text == data[0].Name);
            refreshed.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, refreshed));
            verify("main.cancel-target", replacement.IsCancellationRequested && !second.IsCancellationRequested &&
                Selected?.Id == data[2].Id && CancelLabel.Text.Contains(data[1].Name) &&
                AutomationProperties.GetName(CancelJob).Contains(data[1].Name));
            pending[data[0].Id] = first;
            Status("모의 작업");
            Machines.SelectedItem = _rows.Single(r => r.Value.Id == data[0].Id);
            HandleEscape(repeat: true, tableFocused: true);
            verify("main.escape-repeat", !first.IsCancellationRequested && !second.IsCancellationRequested);
            HandleEscape(repeat: false, tableFocused: true);
            verify("main.escape-selected", first.IsCancellationRequested && !second.IsCancellationRequested);
            Machines.SelectedItem = _rows.Single(r => r.Value.Id == data[2].Id);
            if (_cancelTargets.Length == 1) CancelJob.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, CancelJob));
            verify("main.cancel-single", second.IsCancellationRequested && !CancelJob.IsEnabled && Selected?.Id == data[2].Id);
        }
        finally
        {
            pending.Clear();
            Status("모의 작업 종료");
        }
    }
}

public partial class ProfileDialog
{
    internal void Exercise(Action<string, bool> verify)
    {
        if (original.FromCodex)
        {
            verify("import.readonly", VmPath.IsReadOnly && GuestRoot.IsReadOnly && !Encrypted.IsEnabled);
            verify("import.reuse", TryDraft(3, out var imported) && imported.Vmx == original.Vmx &&
                imported.FromCodex && imported.GuestRoot == original.GuestRoot);
            return;
        }
        verify("wizard.initial", Machine.IsSelected && Machine.IsEnabled && !Back.IsEnabled && !Authentication.IsEnabled);
        VmName.Text = "한글 VM (검증) #1";
        VmPath.Text = @"D:\Demo\소스 및 공백 #1\확인.vmx";
        Tags.Text = "프로젝트, 테스트";
        NextClick(Next, new());
        verify("wizard.credentials", Authentication.IsSelected && NewCredentials.Visibility == Visibility.Collapsed);
        GuestRoot.Text = @"C:\";
        NextClick(Next, new());
        verify("wizard.correction", Authentication.IsSelected && Feedback.Text.Length != 0 && VmName.Text.Contains("#1"));
        GuestRoot.Text = @"C:\Demo\검증 #1";
        NextClick(Next, new());
        verify("wizard.projects", Projects.IsSelected);
        NextClick(Next, new());
        verify("wizard.review", Review.IsSelected && Summary.Text.Contains("#1"));
        BackClick(Back, new());
        verify("wizard.preserve", Projects.IsSelected && TryDraft(3, out var draft) && draft.Ai == Access.None &&
            draft.GuestRoot == GuestRoot.Text && draft.Tags.Length == 2 && draft.Vmx == VmPath.Text);
    }
}

public partial class AiDialog
{
    internal async Task Exercise(Action<string, bool> verify)
    {
        ready = true;
        verify("access.default", Selection() == Access.None && !CaptureAccess.IsEnabled);
        Read.IsChecked = true;
        verify("access.read", Tools(Selection()).Length == 2 && !LaunchAccess.IsEnabled);
        CaptureAccess.IsChecked = true;
        verify("access.capture", Tools(Selection()).Length == 6);
        DeployAccess.IsChecked = true;
        LaunchAccess.IsChecked = true;
        InspectAccess.IsChecked = true;
        InputAccess.IsChecked = true;
        verify("access.input", Tools(Selection()).Contains("vm_key"));
        DeployAccess.IsChecked = false;
        verify("access.revoke", Selection() == (Access.Read | Access.Capture) && !InputAccess.IsEnabled);
        Read.IsChecked = false;
        verify("access.none", Selection() == Access.None && !SaveAccess.IsEnabled);
        void ClickProbe() => Probe.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent, Probe));
        ClickProbe();
        verify("access.progress", active != null && Progress.Visibility == Visibility.Visible &&
            Progress.IsIndeterminate && !Apply.IsEnabled && !SaveAccess.IsEnabled && Probe.Content.Equals("검사 취소"));
        ClickProbe();
        for (int i = 0; active != null && i < 40; i++) await Task.Delay(25);
        verify("access.cancel", ConnectionStatus.Contains("취소") && active == null &&
            Progress.Visibility == Visibility.Collapsed && Probe.IsEnabled);
        ClickProbe();
        verify("access.local-only", CallState.Text == "성공" && ConnectionStatus.Contains("Codex 미검증"));
    }
}

public partial class HistoryDialog
{
    internal void Exercise(Action<string, bool> verify)
    {
        ConfigureLayoutProbe();
        verify("history.large", Records.Items.Count == 500);
        Filter.SelectedIndex = 1;
        verify("history.failed", Records.Items.Count == 167 && Records.SelectedItem is Row { Entry.Code: "AUTH_FAILED" });
        Filter.SelectedIndex = 2;
        verify("history.empty", Records.Items.Count == 0 && Empty.Visibility == Visibility.Visible);
        Filter.SelectedIndex = 0;
        verify("history.reset", Records.Items.Count == 500 && Records.SelectedItem != null);
        var sample = new Row(_rows[1].Entry with { Action = "type", Detail = "INPUT_REQUESTED" }, _profile.Name);
        verify("history.request", sample.Result == "요청됨" && sample.Summary.Contains("반응"));
    }
}
