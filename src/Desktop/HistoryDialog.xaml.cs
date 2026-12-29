using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DK.Vm.Desktop;

public partial class HistoryDialog : Window
{
    private sealed record Row(HistoryEntry Entry, string Name)
    {
        public string Stamp => Entry.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Target => string.IsNullOrWhiteSpace(Entry.VmName) ? Name : Entry.VmName;
        public string Project => string.IsNullOrWhiteSpace(Entry.Project) ? "—" : Entry.Project;
        public string Run => Data.IsId(Entry.RunId) ? Entry.RunId : "—";
        public string Elapsed => Entry.DurationMs >= 1000 ? $"{Entry.DurationMs / 1000.0:N2}초" : $"{Entry.DurationMs:N0} ms";
        public bool HasImage => Entry is { Action: "screenshot", Code: "OK" } && !string.IsNullOrEmpty(Entry.ImageName);
        public string Action => Entry.Action switch
        {
            "start" => "시작", "stop" => "정상 종료", "suspend" => "일시 중지", "observe" => "전원 확인",
            "prepare" => "테스트 준비", "run" => "빠른 실행", "test" => "실행 검증",
            "finish" => "작업 종료", "cleanup" => "시험 자료 정리", "verify" => "실행 창 확인",
            "check" => "연결 검사", "acquire" => "사용권 획득", "renew" => "사용권 연장",
            "release" => "사용권 반환", "recover" => "사용권 회수", "deploy" => "파일 전송",
            "launch" => "실행 요청", "collect" => "결과 조회", "screenshot" => "화면 캡처",
            "inspect" => "UI 조회", "click" => "버튼 호출", "key" => "키 입력", "type" => "문자 입력",
            "snapshots" => "스냅샷 조회", "prune" => "결과 정리", "cancel" => "취소 요청",
            _ => "기타 작업"
        };
        public string Result => Entry.Code switch
        {
            "OK" => Entry.Action is "launch" or "run" or "click" or "type" or "key" ? "요청됨" : "완료",
            "CANCELLED" or "PACK_CANCELLED" => "취소", "NOT_ALLOWED" or "UNSUPPORTED" => "차단", _ => "실패"
        };
        public string Technical => string.IsNullOrWhiteSpace(Entry.Detail) || Entry.Detail == Entry.Code
            ? SafeCode(Entry.Code) : $"{SafeCode(Entry.Code)} · {SafeCode(Entry.Detail)}";
        public string Summary => Entry switch
        {
            { Code: "OK", Action: "launch" or "run" } => "실행 요청을 전달했습니다. 앱의 준비 상태는 확인 전입니다.",
            { Code: "OK", Action: "click" or "type" or "key" } => "입력 요청을 전달했습니다. 앱의 반응을 확인하세요.",
            _ => Messages.Describe(Entry.Code)
        };
        public string Guidance => Entry.Code switch
        {
            "OK" when Entry.Action == "launch" => "결과 조회 또는 캡처로 실행 상태를 확인하세요.",
            "OK" when Entry.Action is "click" or "type" or "key" => "창을 다시 조회하고 화면을 대조하세요.",
            "INPUT_UNCERTAIN" => "다시 입력하지 마세요. 현재 앱 상태를 확인한 뒤 사용권을 처리하세요.",
            "OK" => "—",
            "BUSY" or "REVIEW_REQUIRED" or "LEASE_EXPIRED" => "사용권과 기존 작업의 종료 여부를 확인하세요.",
            "AUTH_FAILED" or "AUTH_REQUIRED" => "VM 속성에서 인증 설정을 확인한 후 연결을 다시 검사하세요.",
            "TIMEOUT" or "CANCELLED" or "GUEST_STEP_FAILED" => "재시도 전에 게스트에서 실행이 끝났는지 확인하세요.",
            "NOT_ALLOWED" => "선택한 VM의 프로젝트와 접근 권한을 확인하세요.",
            "UNSUPPORTED" => "해당 기능의 실기 검증 상태를 확인하세요.",
            _ => "같은 실행 ID의 앞뒤 작업과 연결 상태를 확인하세요."
        };
    }

    private readonly Catalog _db;
    private readonly Profile _profile;
    private readonly History _history;
    private Row[] _rows = [];
    private Lease? _lease;
    private int _retention;
    private bool _ready, _busy, _writing, _closed, _leaseKnown;

    public HistoryDialog(Catalog db, Profile p)
    {
        _db = db;
        _profile = p;
        _history = new History(db);
        InitializeComponent();
        Title = db.Mock ? "작업 기록 · 모의 환경" : "작업 기록";
        Subject.Text = p.Name;
    }

    private static string SafeCode(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')
            ? value : "UNKNOWN";

    private static string ErrorText(Exception ex)
    {
        var code = SafeCode(Messages.Code(ex));
        return $"{Messages.Describe(code)} ({code})";
    }

    private async void DialogLoaded(object sender, RoutedEventArgs e)
    {
        if (_ready) return;
        _ready = true;
        await Reload();
    }

    private void DialogClosing(object? sender, CancelEventArgs e)
    {
        if (_writing) { e.Cancel = true; return; }
        _closed = true;
    }

    private void EnableActions()
    {
        RefreshButton.IsEnabled = Limit.IsEnabled = !_busy;
        ViewImage.IsEnabled = !_busy && Records.SelectedItem is Row { HasImage: true };
        RecoverButton.IsEnabled = !_busy && _leaseKnown && _lease != null &&
            _lease.VmId == _profile.Id && Data.IsId(_lease.RunId);
        PruneButton.IsEnabled = !_busy && _leaseKnown && _lease == null && _retention is >= 50 and <= 50000;
        CloseButton.IsEnabled = !_writing;
        Working.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task Run(string operation, Func<Task<string>> action, bool writing = false)
    {
        if (_busy || _closed) return;
        _busy = true;
        _writing = writing;
        EnableActions();
        Feedback.Text = operation + " 중...";
        try
        {
            string message = await action();
            if (!_closed) Feedback.Text = message;
        }
        catch (Exception ex)
        {
            if (!_closed) Feedback.Text = operation + " · " + ErrorText(ex);
        }
        finally
        {
            _busy = _writing = false;
            if (!_closed)
            {
                if (!_leaseKnown && LeaseText.Text == "조회 중...")
                {
                    LeaseText.Text = "조회 실패 · 새로 고침으로 다시 확인하세요.";
                    if (_rows.Length == 0) Empty.Text = "작업 기록을 읽을 수 없습니다.";
                }
                EnableActions();
            }
        }
    }

    private Task Reload() => Run("기록 조회", LoadEntries);

    private async Task<string> LoadEntries()
    {
        _leaseKnown = false;
        _lease = null;
        LeaseText.Text = "조회 중...";
        int count = Limit.SelectedItem is ComboBoxItem { Tag: string text } && int.TryParse(text, out int n) ? n : 500;
        var data = await Task.Run(() =>
        {
            var rows = _history.Read(_profile.Id, count).Select(e => new Row(e, _profile.Name)).ToArray();
            Lease? lease = null;
            int retention = 0;
            string? leaseProblem = null;
            try { lease = _history.Inspect(_profile); }
            catch (Exception ex) { leaseProblem = ErrorText(ex); }
            try { retention = Preferences.Load(_db.Root).RetentionMb; }
            catch (Exception ex) when (ex is VmException or IOException or UnauthorizedAccessException) { }
            return (rows, lease, retention, leaseProblem);
        });
        if (_closed) return "";
        _rows = data.rows;
        _lease = data.lease;
        _leaseKnown = data.leaseProblem == null;
        _retention = data.retention;
        LeaseText.Text = data.leaseProblem ?? DescribeLease(data.lease);
        PruneButton.ToolTip = _retention is >= 50 and <= 50000
            ? $"저장 한도 {_retention:N0} MB를 초과한 경우에만 정리합니다."
            : "설정에서 결과 보관 용량을 확인하세요.";
        ApplyFilter();
        if (_retention is < 50 or > 50000) return "설정에서 보관 용량을 확인하세요. 결과 정리를 사용할 수 없습니다.";
        return $"{(_db.Mock ? "모의 환경 · " : "")}최근 {_rows.Length:N0}건 조회 · 보관 한도 {_retention:N0} MB";
    }

    private static string DescribeLease(Lease? lease)
    {
        if (lease == null) return "사용 중인 작업 없음";
        string who = lease.Caller switch { Caller.Desktop => "관리 앱", Caller.Cli => "CLI", Caller.Mcp => "MCP", _ => "기타" };
        string stage = lease.Caller != Caller.Cli && !LeaseGuard.Alive(lease) ? "이전 작업 종료 여부 확인 필요" :
            lease.Uncertain ? "결과 확인 필요" : lease.Active ? "실행 여부 확인 필요" :
            lease.Stage == "requested" && lease.Expires <= DateTimeOffset.UtcNow ? "만료 · 게스트 앱 확인 필요" : "사용권 보유";
        string project = string.IsNullOrWhiteSpace(lease.Project) ? "" : lease.Project + " · ";
        return $"{stage} · {who} · {project}만료 시각 {lease.Expires.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    }

    private void ApplyFilter()
    {
        var previous = Records.SelectedItem as Row;
        var order = Records.Items.SortDescriptions.ToArray();
        var visible = Filter.SelectedIndex switch
        {
            1 => _rows.Where(r => r.Entry.Code != "OK").ToArray(),
            2 => _rows.Where(r => r.Entry.Action == "screenshot").ToArray(),
            _ => _rows
        };
        Records.ItemsSource = visible;
        Records.Items.SortDescriptions.Clear();
        foreach (var sort in order)
        {
            Records.Items.SortDescriptions.Add(sort);
            var column = Records.Columns.FirstOrDefault(c => c.SortMemberPath == sort.PropertyName);
            if (column != null) column.SortDirection = sort.Direction;
        }
        Counter.Text = $"{visible.Length:N0} / {_rows.Length:N0}건";
        Empty.Text = _rows.Length == 0 ? "저장된 작업 기록이 없습니다." : "조건에 맞는 기록이 없습니다.";
        Empty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Records.SelectedItem = visible.FirstOrDefault(r => r == previous) ?? Records.Items.Cast<Row>().FirstOrDefault();
        if (Records.SelectedItem != null) Records.ScrollIntoView(Records.SelectedItem);
        UpdateDetails();
    }

    private void UpdateDetails()
    {
        var item = Records.SelectedItem as Row;
        RecordTitle.Text = item == null ? "기록 상세" : $"{item.Action} · {item.Result} · {item.Target} · {item.Project}";
        Details.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        EnableActions();
    }

    private void RecordChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdateDetails();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) ApplyFilter();
    }

    private async void LimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) await Reload();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await Reload();

    private async void HistoryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5 || e.IsRepeat || e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        await Reload();
    }

    private async void ImageClick(object sender, RoutedEventArgs e)
    {
        if (Records.SelectedItem is not Row { HasImage: true } selected) return;
        await Run("캡처 조회", async () =>
        {
            var bitmap = await Task.Run(() =>
            {
                var file = _history.Image(selected.Entry);
                if (file == null) return null;
                using var stream = File.OpenRead(file);
                var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                frame.Freeze();
                return frame;
            });
            if (_closed || !Equals(Records.SelectedItem, selected)) return "선택한 기록이 변경되었습니다.";
            if (bitmap == null) return "저장된 캡처를 찾을 수 없습니다. 보관 용량 정리 여부를 확인하세요.";
            var content = new DockPanel();
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
            AutomationProperties.SetName(image, "작업 기록 화면 캡처");
            var close = new Button { Content = "닫기", IsCancel = true, Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(close, Dock.Bottom);
            content.Children.Add(close);
            content.Children.Add(image);
            var viewer = new Window
            {
                Title = $"{(_db.Mock ? "모의 캡처" : "화면 캡처")} · {selected.Target} · {selected.Stamp}",
                Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = ActualWidth, Height = ActualHeight, MinWidth = 360, MinHeight = 240, Content = content
            };
            viewer.ShowDialog();
            return $"{selected.Stamp} · {bitmap.PixelWidth} × {bitmap.PixelHeight}";
        });
    }

    private async Task Change(string operation, Func<string> apply)
    {
        await Run(operation, async () =>
        {
            string result;
            try { result = await Task.Run(apply); }
            catch (Exception ex) { result = operation + " · " + ErrorText(ex); }
            try { await LoadEntries(); }
            catch (Exception ex) { result += " · 기록 새로 고침 실패 · " + ErrorText(ex); }
            return result;
        }, writing: true);
    }

    private async void RecoverClick(object sender, RoutedEventArgs e)
    {
        if (_lease is not { } lease || !RecoverButton.IsEnabled) return;
        string prompt = $"{_profile.Name}\n{DescribeLease(lease)}\n실행 ID  {lease.RunId}\n\n" +
            "작업 소유 프로그램과 게스트 작업이 모두 종료되었음을 확인했습니까?\n" +
            "확인했다면 이 작업의 사용권을 회수합니다. 실행 중인 작업은 강제로 종료하지 않습니다.";
        if (MessageBox.Show(this, prompt, "사용권 회수", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Change("사용권 회수", () =>
        {
            _history.Recover(_profile, lease.RunId, reviewed: true);
            return "확인한 작업의 사용권을 회수했습니다.";
        });
    }

    private async void PruneClick(object sender, RoutedEventArgs e)
    {
        if (!PruneButton.IsEnabled) return;
        int limit = _retention;
        string prompt = $"{_profile.Name} · 보관 한도 {limit:N0} MB\n\n" +
            "한도를 초과하면 이 앱이 만든 결과 중 7일이 지난 작업의 파일을 오래된 순으로 정리합니다.\n" +
            "정리한 결과와 캡처는 되돌릴 수 없습니다. 계속하시겠습니까?";
        if (MessageBox.Show(this, prompt, "오래된 결과 정리", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Change("결과 정리", () =>
        {
            if (Preferences.Load(_db.Root).RetentionMb != limit) throw new VmException("STALE");
            long removed = _history.Prune(_profile, (long)limit * 1024 * 1024);
            return removed == 0 ? "정리할 결과가 없습니다." : $"{removed:N0}바이트를 정리했습니다.";
        });
    }
}
