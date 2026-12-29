using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.IO;

namespace DK.Vm.Desktop;

// The launch request is a milestone, not evidence that a window is ready.
// Keep the same lease while the user checks the app and captures evidence.
internal sealed class TestSession : Window
{
    readonly Catalog db;
    readonly Profile vm;
    readonly Reply claim;
    readonly Operations ops;
    readonly CancellationToken token;
    readonly TextBlock status, summary;
    readonly Button preview, capture, collect, inspect, finish;
    readonly Image view = new() { Stretch = System.Windows.Media.Stretch.Uniform };
    readonly DispatcherTimer renew = new() { Interval = TimeSpan.FromMinutes(4) };
    readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool busy, closing, expired, failed;
    bool? inspected;
    readonly string name;
    public bool Confirmed { get; private set; }

    public TestSession(Window owner, Catalog db, Profile vm, Reply claim, string name, CancellationToken token)
    {
        Owner = owner;
        this.db = db;
        this.vm = vm;
        this.claim = claim;
        this.name = name;
        this.token = token;
        ops = new Operations(db);
        Title = $"{vm.Name} · 실행 확인" + (db.Mock ? " · 모의 환경" : "");
        MinWidth = 560; MinHeight = 350; Width = 850; Height = 570;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(16) };
        Content = panel;
        void Top(UIElement element) { DockPanel.SetDock(element, Dock.Top); panel.Children.Add(element); }
        summary = Forms.Note((name == "" ? "빠른 실행" : $"프로젝트  {name}") + $" · 작업 ID  {claim.RunId}");
        Top(summary);
        var actions = new WrapPanel();
        Top(actions);
        preview = Forms.Button("화면 보기...", (_, _) =>
        {
            if (expired || busy || closing) return;
            new ScreenViewer(this, db, vm, claim, view.Source as BitmapSource, token: token).ShowDialog();
        });
        capture = Forms.Button("화면 캡처", async (_, _) => await Step("screenshot"));
        collect = Forms.Button("결과 가져오기", async (_, _) => await Step("collect"));
        inspect = Forms.Button("창 확인", async (_, _) => await Step("inspect"));
        ToolTipService.SetShowOnDisabled(inspect, true);
        finish = Forms.Button("확인 종료 및 사용권 반환", (_, _) =>
        {
            Confirmed = !busy && !closing && !expired && !failed && !token.IsCancellationRequested;
            Close();
        });
        foreach (var button in new[] { preview, capture, collect, inspect, finish }) actions.Children.Add(button);
        status = Forms.Note("시작 요청을 전달했습니다. 창이 준비됐는지 확인하세요. " +
            (name == "" ? "게스트 앱을 닫고 ‘확인 종료’를 누르면 시험 자료를 정리합니다. " +
                (vm.Development?.StopAfter == true ? "자동으로 시작한 VM은 정리 후 정상 종료합니다. " : "") +
                "×로 닫으면 전원과 자료를 유지합니다." :
            "사용권을 반환해도 게스트 앱은 종료되지 않습니다."));
        Top(status);
        panel.Children.Add(view);
        UpdateControls();
        Closing += (_, e) =>
        {
            closing = true;
            renew.Stop();
            if (busy) { e.Cancel = true; status.Text = "진행 중인 작업을 마친 뒤 사용권을 반환합니다."; }
        };
        Closed += (_, _) => finished.TrySetResult();
        renew.Tick += async (_, _) => { if (!busy && !closing) await Step("renew"); };
    }

    public async Task<string> Observe()
    {
        token.ThrowIfCancellationRequested();
        Show();
        using var registration = token.Register(() => Dispatcher.InvokeAsync(() => { if (IsVisible) Close(); }));
        renew.Start();
        await finished.Task;
        token.ThrowIfCancellationRequested();
        if (expired) return "사용권을 유지하지 못했습니다. 작업 기록을 확인하세요.";
        return inspected switch
        {
            true => db.Mock ? "모의 창을 확인했습니다." : "실행한 앱의 창을 확인했습니다. 게스트 앱은 계속 실행될 수 있습니다.",
            false => "시작 요청 후 창 확인에 실패했습니다. 작업 기록과 게스트 화면을 확인하세요.",
            null => "시작 요청을 보냈습니다. 앱 창은 확인하지 않았습니다."
        };
    }

    void UpdateControls()
    {
        if (name == "")
        {
            finish.IsEnabled = !busy && !closing;
            if (failed || expired) finish.Content = "자료 유지 및 사용권 반환";
        }
        preview.IsEnabled = capture.IsEnabled = !expired && !busy && (db.Mock || VMwareBackend.Enabled("screenshot"));
        collect.IsEnabled = !expired && !busy && (db.Mock || VMwareBackend.Enabled("collect"));
        inspect.IsEnabled = !expired && !busy && (db.Mock || vm.FromCodex && VMwareBackend.Enabled("inspect"));
        inspect.ToolTip = expired ? "사용권을 확인하세요." : !db.Mock && (!vm.FromCodex || !VMwareBackend.Enabled("inspect"))
            ? "현재 VM에서는 앱의 실제 창 확인을 사용할 수 없습니다." : null;
    }

    async Task Step(string action)
    {
        if (busy || closing || expired) return;
        if (action == "inspect") inspected = false;
        busy = true;
        UpdateControls();
        if (action != "renew") status.Text = "확인 중…";
        try
        {
            var result = await ops.Invoke(new(action, vm.Id, claim.LeaseId, claim.RunId, name), Caller.Desktop, token);
            if (!result.Ok)
            {
                failed = true;
                if (result.Code is "LEASE_EXPIRED" or "REVIEW_REQUIRED" or "NOT_ALLOWED" || action == "renew" && result.Code != "BUSY")
                {
                    expired = true;
                    renew.Stop();
                }
                status.Text = Messages.Describe(result.Code) + " (" + result.Code + ")" +
                    (expired ? "  창을 닫고 작업 기록을 확인하세요." : "");
                return;
            }
            if (action == "inspect") inspected = true;
            if (action == "screenshot" && result.Picture != null)
            {
                using var stream = new MemoryStream(result.Picture, false);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                view.Source = bitmap;
                status.Text = db.Mock ? "모의 테스트 패턴을 받았습니다." : $"화면 확인  {DateTime.Now:HH:mm:ss}";
            }
            else if (action == "inspect" && result.Evidence is UiEvidence frame)
            {
                var label = frame.Mock ? "모의 창" : "전경 창";
                status.Text = $"{label} · {frame.Width} × {frame.Height} · {frame.Dpi} DPI · 확인한 요소 {frame.Items.Length}개" +
                    (frame.Items.Any(x => x.Focused) ? " · 입력 포커스 확인" : "");
            }
            else if (action == "collect") status.Text = "실행 요청의 결과를 회수했습니다. 실제 창의 상태는 별도로 확인하세요.";
        }
        catch
        {
            failed = true;
            status.Text = "결과를 읽지 못했습니다. 작업 기록을 확인하세요.";
        }
        finally
        {
            busy = false;
            UpdateControls();
            if (closing && IsVisible) Close();
        }
    }
}
