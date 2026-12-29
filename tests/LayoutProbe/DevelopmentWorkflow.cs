using System.Windows;
using System.Windows.Media.Imaging;

namespace DK.Vm.Desktop;

public partial class DevelopmentDialog
{
    internal void ConfigureLayoutProbe()
    {
        Allow.IsChecked = true;
        Register.IsChecked = true;
    }

    internal void Exercise(Action<string, bool> verify)
    {
        verify("development.defaults", Allow.IsChecked == false && Register.IsEnabled == false &&
            AutoStart.IsChecked == true && StartHidden.IsChecked == true && StopAfter.IsChecked == false);
        ConfigureLayoutProbe();
        verify("development.preview", Register.IsEnabled && Preview.Visibility == Visibility.Visible &&
            Changes.Text.Contains("vm_prepare") && Changes.Text.Contains("vm_finish") && Changes.Text.Contains("300"));
        Allow.IsChecked = false;
        verify("development.disable", Register.IsChecked == false && !Register.IsEnabled && Preview.Visibility == Visibility.Collapsed);
        Days.Text = "0";
        SaveClick(Save, new());
        verify("development.retention", More.IsExpanded && Feedback.Text.Contains("365") && SavedId == null);
        verify("development.unchanged", dev.Default == null && preview != null && !File.Exists(preview.Target));
    }
}

public partial class QuickDialog
{
    internal void ConfigureLayoutProbe()
    {
        source = @"D:\모의 빌드\한글 및 공백 #1";
        SourceName.Text = source;
        Scope.Text = "선택한 폴더의 모든 파일과 하위 폴더를 전송합니다.";
        Apps.ItemsSource = new[] { "dkvm.exe", "검사용 앱.exe" };
        Apps.IsEnabled = true;
        Apps.SelectedIndex = 1;
    }

    internal async Task Exercise(Action<string, bool> verify)
    {
        verify("quick.empty", !Run.IsEnabled && !Apps.IsEnabled);
        await Scan(App.CliPath);
        verify("quick.single", Run.IsEnabled && Executable == "dkvm.exe" && PackagePath == App.CliPath);
        await Scan(Path.GetDirectoryName(App.CliPath)!);
        verify("quick.ambiguous", !Run.IsEnabled && Apps.Items.Count == 2 && Apps.SelectedIndex == -1);
        Apps.SelectedItem = "검사용 앱.exe";
        verify("quick.select", Run.IsEnabled && Executable == "검사용 앱.exe");
        await Scan(Path.Combine(App.Database.Root, "missing.exe"));
        verify("quick.clear-on-error", !Run.IsEnabled && Executable == "" && PackagePath == "");
    }
}

public partial class ScreenViewer
{
    internal static ScreenViewer ForProbe(Profile profile)
    {
        using var stream = new MemoryStream(DemoImage.Build(profile.Id), false);
        var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        bitmap.Freeze();
        return new ScreenViewer(null, App.Database, profile, initial: bitmap, stamp: "모의 화면");
    }

    internal async Task Exercise(Action<string, bool> verify)
    {
        var initial = CurrentImage.Source;
        verify("viewer.initial", Save.IsEnabled && Compare.IsEnabled && !timer.IsEnabled && initial != null);
        Compare.IsChecked = true;
        for (int i = 0; busy && i < 100; i++) await Task.Delay(20);
        verify("viewer.refresh", !busy && CurrentImage.Source is BitmapSource { PixelWidth: 480, PixelHeight: 270 } &&
            CurrentImage.Source != initial);
        verify("viewer.compare", BeforeImage.Source == initial && BeforePane.Visibility == Visibility.Visible);
        Zoom.SelectedIndex = 4;
        ResizeImages();
        verify("viewer.zoom", CurrentImage.Width > 0 && CurrentImage.Width == BeforeImage.Width);
        Zoom.SelectedIndex = 0;
        ResizeImages();
        Compare.IsChecked = false;
        verify("viewer.fit", double.IsNaN(CurrentImage.Width) && BeforeImage.Source == null &&
            BeforePane.Visibility == Visibility.Collapsed);
        verify("viewer.scratch", !Directory.EnumerateFiles(Path.Combine(App.Database.Root, "preview")).Any());
        string path = LocalPath.Below(App.Database.Root, "preview-saved.png");
        await SavePngAsync((BitmapSource)CurrentImage.Source!, path);
        using var file = File.OpenRead(path);
        var image = new PngBitmapDecoder(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        verify("viewer.save", image.PixelWidth == 480 && image.PixelHeight == 270);
    }
}
