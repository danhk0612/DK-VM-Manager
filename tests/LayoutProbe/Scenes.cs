using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DK.Vm.Desktop;

// These partial-class additions exist in the test assembly only.
public partial class MainWindow
{
    internal void ConfigureLayoutProbe(IReadOnlyList<Profile> profiles, bool minimum)
    {
        _skipLayoutSave = true;
        SetProfiles(profiles, profiles[minimum ? 4 : 2].Id);
        // Populate the same view as the app while rendering. No actual guest job runs.
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        pending.Add(profiles[4].Id, first);
        if (!minimum) pending.Add(profiles[2].Id, second);
        try { Report("모의 환경 · 연결 상태와 작업 결과를 확인합니다.", pending.Count, "로컬 MCP 통과 · Codex 미검증"); }
        finally { pending.Clear(); }
    }
}

public partial class ProfileDialog
{
    internal void ConfigureLayoutProbe(string page)
    {
        switch (page)
        {
            case "projects":
                Pages.SelectedItem = Projects;
                break;
            case "auth":
                NextClick(Next, new());
                GuestRoot.Text = @"C:\";
                NextClick(Next, new());
                break;
            case "review":
                state = new(Power.Running, Link.Ready, Link.Failed, Checked: DateTimeOffset.Now, Code: "AUTH_FAILED");
                Review.IsEnabled = true;
                Pages.SelectedItem = Review;
                break;
        }
    }
}

public partial class AiDialog
{
    internal void ConfigureLayoutProbe() => ShowPage();
}

public partial class HistoryDialog
{
    internal void ConfigureLayoutProbe()
    {
        _ready = _leaseKnown = true;
        _retention = 500;
        _rows = Enumerable.Range(0, 500).Select(i =>
        {
            var entry = new HistoryEntry(DateTimeOffset.UtcNow.AddMinutes(-i), _profile.Id, "한글 프로젝트 #1",
                i % 3 == 0 ? "check" : "deploy", i % 3 == 0 ? "AUTH_FAILED" : "OK",
                i * 87, (i + 1).ToString("x32"), VmName: _profile.Name);
            return new Row(entry, _profile.Name);
        }).ToArray();
        LeaseText.Text = DescribeLease(null);
        Feedback.Text = "모의 환경 · 최근 500건 조회 · 보관 한도 500 MB";
        ApplyFilter();
    }
}

internal static class Scenes
{
    public static readonly string[] Names = ["main", "main-min", "register", "auth", "projects", "review", "ai", "history",
        "development", "quick", "viewer"];

    private static Window Create(string scene, IReadOnlyList<Profile> profiles)
    {
        switch (scene)
        {
            case "main":
            case "main-min":
                var main = new MainWindow();
                main.ConfigureLayoutProbe(profiles, scene == "main-min");
                return main;
            case "register":
            case "auth":
            case "review":
            case "projects":
                var dialog = new ProfileDialog(scene == "projects" ? profiles[3] : null, false, true,
                    (_, _) => throw new InvalidOperationException());
                dialog.ConfigureLayoutProbe(scene);
                return dialog;
            case "ai":
                var ai = new AiDialog(App.Database, profiles[4] with { Ai = Access.Read | Access.Capture | Access.Logs },
                    _ => throw new InvalidOperationException());
                ai.ConfigureLayoutProbe();
                return ai;
            case "history":
                var history = new HistoryDialog(App.Database, profiles[0]);
                history.ConfigureLayoutProbe();
                return history;
            case "development":
                var setup = new DevelopmentDialog(App.Database, profiles[0]);
                setup.ConfigureLayoutProbe();
                return setup;
            case "quick":
                var quick = new QuickDialog(profiles[4], true, null);
                quick.ConfigureLayoutProbe();
                return quick;
            case "viewer":
                return ScreenViewer.ForProbe(profiles[0]);
            default: throw new ArgumentOutOfRangeException(nameof(scene));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Frame { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectExForDpi(ref Frame rect, uint style, bool menu, uint exStyle, uint dpi);

    private static void SetDimensions(Sample sample, Window window)
    {
        var target = sample.Target;
        if (sample.Scene == "main")
        {
            // The entire display is treated as a synthetic client canvas. No shell or title bar is drawn.
            sample.PixelWidth = target.Width;
            sample.PixelHeight = target.Height;
        }
        else
        {
            var border = new Frame();
            const uint overlappedWindow = 0x00cf0000;
            if (!AdjustWindowRectExForDpi(ref border, overlappedWindow, false, 0, (uint)target.Dpi))
                throw new InvalidOperationException();
            bool minimum = sample.Scene != "register";
            double width = minimum ? window.MinWidth : window.Width;
            double height = minimum ? window.MinHeight : window.Height;
            sample.PixelWidth = (int)Math.Floor(width * target.Scale) - (border.Right - border.Left);
            sample.PixelHeight = (int)Math.Floor(height * target.Scale) - (border.Bottom - border.Top);
        }
        sample.WidthDip = sample.PixelWidth / target.Scale;
        sample.HeightDip = sample.PixelHeight / target.Scale;
    }

    private static Border CreateSurface(Window window, Sample sample)
    {
        var content = (FrameworkElement)window.Content;
        var scope = NameScope.GetNameScope(window);
        window.Content = null;
        var root = new Border
        {
            Language = window.Language, FlowDirection = window.FlowDirection,
            UseLayoutRounding = window.UseLayoutRounding, SnapsToDevicePixels = window.SnapsToDevicePixels
        };
        if (scope != null) NameScope.SetNameScope(root, scope);
        root.Resources.MergedDictionaries.Add(window.Resources);
        foreach (System.Windows.Input.CommandBinding command in window.CommandBindings)
            root.CommandBindings.Add(command);
        root.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        root.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
        TextElement.SetFontSize(root, window.FontSize);
        TextElement.SetFontFamily(root, window.FontFamily);
        TextOptions.SetTextFormattingMode(root, TextOptions.GetTextFormattingMode(window));
        root.Child = content;
        VisualTreeHelper.SetRootDpi(root, new DpiScale(sample.Target.Scale, sample.Target.Scale));
        sample.RootDpi = VisualTreeHelper.GetDpi(root).PixelsPerInchX;
        sample.ContentDpi = VisualTreeHelper.GetDpi(content).PixelsPerInchX;
        if (Math.Abs(sample.RootDpi - sample.Target.Dpi) > .01 || Math.Abs(sample.ContentDpi - sample.Target.Dpi) > .01)
            throw new InvalidOperationException();
        return root;
    }

    public static async Task Render(App app, Sample sample, IReadOnlyList<Profile> profiles)
    {
        var window = Create(sample.Scene, profiles);
        try
        {
            sample.Stage = "size";
            SetDimensions(sample, window);
            sample.Stage = "attach";
            var root = CreateSurface(window, sample);
            var size = new Size(sample.WidthDip, sample.HeightDip);
            sample.Stage = "layout";
            for (int i = 0; i < 8; i++)
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (i > 0 && root.IsMeasureValid && root.IsArrangeValid) break;
            }
            if (!root.IsMeasureValid || !root.IsArrangeValid) throw new InvalidOperationException();
            sample.Stage = "render";
            SaveImage(app, sample, root);
            sample.Stage = "inspect";
            GeometryChecks.Run(root, sample);
            root.Child = null;
        }
        finally { window.Close(); }
    }

    private static void SaveImage(App app, Sample sample, Border root)
    {
        var bitmap = new RenderTargetBitmap(sample.PixelWidth, sample.PixelHeight, sample.Target.Dpi,
            sample.Target.Dpi, PixelFormats.Pbgra32);
        bitmap.Render(root);
        int[] scan = new int[sample.PixelWidth];
        var colors = new HashSet<int>();
        for (int y = 0; y < sample.PixelHeight && colors.Count < 5; y += Math.Max(1, sample.PixelHeight / 100))
        {
            bitmap.CopyPixels(new Int32Rect(0, y, sample.PixelWidth, 1), scan, sample.PixelWidth * 4, 0);
            foreach (int pixel in scan)
                if ((pixel >>> 24) != 0) colors.Add(pixel);
        }
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = app.Create(sample.Image)) png.Save(stream);
        sample.Stage = "png";
        using var read = File.OpenRead(LocalPath.Below(app.Output, sample.Image));
        var frame = new PngBitmapDecoder(read, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
        sample.PngDpi = frame.DpiX;
        if (frame.PixelWidth != sample.PixelWidth || frame.PixelHeight != sample.PixelHeight ||
            Math.Abs(frame.DpiX - sample.Target.Dpi) > .1 || Math.Abs(frame.DpiY - sample.Target.Dpi) > .1 || colors.Count < 2)
            throw new InvalidDataException();
    }
}
