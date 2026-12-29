using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

public partial class ScreenViewer : Window
{
    readonly Func<CancellationToken, Task<Reply>> read;
    readonly DispatcherTimer timer = new();
    readonly CancellationTokenSource lifetime;
    readonly string hint;
    bool busy, closing, expanded;
    WindowState savedState;

    public ScreenViewer(Window? owner, Catalog db, Profile vm, Reply? claim = null,
        BitmapSource? initial = null, string? stamp = null, CancellationToken token = default)
    {
        if (owner != null) Owner = owner;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ops = new Operations(db);
        var request = new Request("preview", vm.Id, claim?.LeaseId ?? "", claim?.RunId ?? "", Expected: vm);
        read = ct => ops.Invoke(request, Caller.Desktop, ct);
        hint = db.Mock ? "모의 화면입니다." : "게스트 전체 화면이 표시됩니다. 미리보기는 저장되지 않습니다.";
        InitializeComponent();
        Title = $"{vm.Name} · 화면 미리보기" + (db.Mock ? " · 모의 환경" : "");
        Feedback.Text = hint;
        if (initial != null) Display(initial, stamp ?? "최근 캡처");
        timer.Tick += async (_, _) =>
        {
            if (IsActive && WindowState != WindowState.Minimized) await ReadAsync();
        };
        Loaded += async (_, _) => { if (initial == null) await ReadAsync(); };
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(ResizeImages);
        Closed += (_, _) => { timer.Stop(); lifetime.Dispose(); };
    }

    void Display(BitmapSource frame, string time)
    {
        CurrentImage.Source = frame;
        CurrentTitle.Text = $"{time}   {frame.PixelWidth} × {frame.PixelHeight}";
        Save.IsEnabled = Compare.IsEnabled = true;
        ResizeImages();
    }

    async Task ReadAsync()
    {
        if (busy || closing || lifetime.IsCancellationRequested) return;
        busy = true;
        timer.Stop();
        Refresh.IsEnabled = Save.IsEnabled = false;
        Feedback.Text = "화면을 가져오는 중…";
        try
        {
            var reply = await read(lifetime.Token);
            if (!reply.Ok || reply.Picture == null) throw new VmException(reply.Ok ? "CAPTURE_FAILED" : reply.Code);
            var frame = await Task.Run(() =>
            {
                using var stream = new MemoryStream(reply.Picture, false);
                var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                bitmap.Freeze();
                return bitmap;
            }, lifetime.Token);
            Display(frame, $"현재 화면   {DateTime.Now:HH:mm:ss}");
            Feedback.Text = Compare.IsChecked == true ? "고정한 화면과 현재 화면을 비교합니다. PNG 저장은 현재 화면에 적용됩니다." : hint;
        }
        catch (Exception ex)
        {
            Interval.SelectedIndex = 0;
            Feedback.Text = Messages.Describe(Messages.Code(ex)) +
                (CurrentImage.Source == null ? "" : " 이전 화면을 표시합니다.");
        }
        finally { ResumeViewer(); }
    }

    void ResumeViewer()
    {
        busy = false;
        Refresh.IsEnabled = true;
        Save.IsEnabled = CurrentImage.Source != null;
        if (closing) Close();
        else if (Interval.SelectedIndex > 0) timer.Start();
    }

    void ViewerClosing(object? sender, CancelEventArgs e)
    {
        closing = true;
        timer.Stop();
        lifetime.Cancel();
        if (busy) { e.Cancel = true; Feedback.Text = "화면 작업을 마치는 중…"; }
    }

    async void RefreshClick(object sender, RoutedEventArgs e) => await ReadAsync();
    void CloseClick(object sender, RoutedEventArgs e) => Close();

    void IntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        timer.Stop();
        if (Interval.SelectedIndex <= 0) return;
        timer.Interval = TimeSpan.FromSeconds(Interval.SelectedIndex switch { 1 => 5, 2 => 10, _ => 30 });
        if (!busy && !closing) timer.Start();
    }

    async void CompareChanged(object sender, RoutedEventArgs e)
    {
        bool compare = Compare.IsChecked == true;
        BeforeImage.Source = compare ? CurrentImage.Source : null;
        BeforeTitle.Text = compare ? "기준  " + CurrentTitle.Text.Replace("현재 화면", "") : "";
        BeforePane.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        BeforeColumn.Width = compare ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ResizeImages();
        if (compare) await ReadAsync();
        else Feedback.Text = hint;
    }

    void ResizeImages()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = Zoom.SelectedIndex switch { 1 => .5, 2 => 1, 3 => 1.5, 4 => 2, _ => 0 };
        void Update(Image image, ScrollViewer scroll)
        {
            if (image.Source is not BitmapSource bitmap) return;
            image.Width = scale == 0 ? double.NaN : bitmap.PixelWidth * scale / dpi.DpiScaleX;
            image.Height = scale == 0 ? double.NaN : bitmap.PixelHeight * scale / dpi.DpiScaleY;
            scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility =
                scale == 0 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }
        Update(CurrentImage, CurrentScroll);
        Update(BeforeImage, BeforeScroll);
    }

    void Synchronize(object sender, ScrollChangedEventArgs e)
    {
        if (!IsLoaded || Compare.IsChecked != true || Zoom.SelectedIndex <= 0 ||
            CurrentImage.Width != BeforeImage.Width || CurrentImage.Height != BeforeImage.Height) return;
        var other = sender == CurrentScroll ? BeforeScroll : CurrentScroll;
        if (e.HorizontalChange != 0 && other.HorizontalOffset != e.HorizontalOffset)
            other.ScrollToHorizontalOffset(e.HorizontalOffset);
        if (e.VerticalChange != 0 && other.VerticalOffset != e.VerticalOffset)
            other.ScrollToVerticalOffset(e.VerticalOffset);
    }

    void ZoomChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) ResizeImages();
    }

    void ToggleFullScreen()
    {
        if (!expanded) savedState = WindowState;
        WindowState = WindowState.Normal;
        expanded = !expanded;
        WindowStyle = expanded ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = expanded ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = expanded ? WindowState.Maximized : savedState;
        Expand.Content = expanded ? "창으로" : "전체 화면";
    }

    void ExpandClick(object sender, RoutedEventArgs e) => ToggleFullScreen();

    async void ViewerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.IsRepeat || e.KeyboardDevice.Modifiers != ModifierKeys.None || Zoom.IsDropDownOpen || Interval.IsDropDownOpen) return;
        if (e.Key == Key.F11 || e.Key == Key.Escape && expanded) ToggleFullScreen();
        else if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.F5) { e.Handled = true; await ReadAsync(); }
        else return;
        e.Handled = true;
    }

    async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (busy || CurrentImage.Source is not BitmapSource frame) return;
        busy = true;
        timer.Stop();
        Save.IsEnabled = Refresh.IsEnabled = false;
        var picker = new SaveFileDialog
        {
            Title = "현재 화면 저장", Filter = "PNG 이미지|*.png", DefaultExt = ".png",
            FileName = $"DK-VM-{DateTime.Now:yyyyMMdd-HHmmss}.png", OverwritePrompt = true
        };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            await SavePngAsync(frame, picker.FileName);
            Feedback.Text = "현재 화면을 PNG로 저장했습니다.";
        }
        catch { Feedback.Text = "이미지를 저장할 수 없습니다. 다른 로컬 PNG 파일을 선택하세요."; }
        finally { ResumeViewer(); }
    }

    static Task SavePngAsync(BitmapSource frame, string fileName) => Task.Run(() =>
    {
        string path = LocalPath.Plain(fileName);
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw new VmException("INVALID_PATH");
        using var buffer = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        encoder.Save(buffer);
        File.WriteAllBytes(path, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    });
}
