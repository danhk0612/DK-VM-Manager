using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

public partial class QuickDialog : Window
{
    int revision;
    readonly bool mock;
    string source = "";
    public string PackagePath => source;
    public string Executable => Apps.SelectedItem as string ?? "";

    public QuickDialog(Profile target, bool demo, string? path)
    {
        InitializeComponent();
        mock = demo;
        Subject.Text = target.Name + (demo ? " · 모의 환경" : "");
        Subject.ToolTip = target.Vmx;
        Feedback.Text = demo ? "모의 실행에서는 실제 VM에 파일을 전송하지 않습니다." : "민감한 자료가 없는 빌드만 선택하세요.";
        Closed += (_, _) => ++revision;
        if (path != null) Loaded += async (_, _) => await Scan(path);
    }

    internal static string? DroppedPath(IDataObject data)
    {
        try
        {
            return data.GetDataPresent(DataFormats.FileDrop) &&
                data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files ? files[0] : null;
        }
        catch { return null; }
    }

    async void SelectFile(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new OpenFileDialog
            {
                Title = "전송할 실행 파일 또는 ZIP 선택", Filter = "실행 파일과 ZIP|*.exe;*.zip",
                DereferenceLinks = false
            };
            if (picker.ShowDialog(this) == true) await Scan(picker.FileName);
        }
        catch { Feedback.Text = "파일 선택 창을 열지 못했습니다. 이 창으로 파일을 끌어 놓으세요."; }
    }

    async void SelectFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new OpenFolderDialog { Title = "빌드 폴더 선택", DereferenceLinks = false };
            if (picker.ShowDialog(this) == true) await Scan(picker.FolderName);
        }
        catch { Feedback.Text = "폴더 선택 창을 열지 못했습니다. 이 창으로 폴더를 끌어 놓으세요."; }
    }

    void FileDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedPath(e.Data) == null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    async void FileDropped(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DroppedPath(e.Data) is { } path) await Scan(path);
    }

    async Task Scan(string path)
    {
        int generation = ++revision;
        source = "";
        SourceName.Text = path;
        Scope.Text = "";
        Apps.ItemsSource = null;
        Apps.IsEnabled = Run.IsEnabled = false;
        Feedback.Text = "실행할 프로그램을 찾고 있습니다.";
        Checking.Visibility = Visibility.Visible;
        try
        {
            var scan = await Task.Run(() =>
            {
                var local = LocalPath.Plain(path);
                return (local, files: Development.Applications(local), folder: Directory.Exists(local));
            });
            if (generation != revision) return;
            source = scan.local;
            Scope.Text = scan.folder ? "선택한 폴더의 모든 파일과 하위 폴더를 전송합니다."
                : source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    ? "ZIP 내부의 모든 파일을 전송합니다." : "선택한 EXE 파일 하나만 전송합니다.";
            Apps.ItemsSource = scan.files;
            Apps.IsEnabled = scan.files.Length > 0;
            if (scan.files.Length == 1) Apps.SelectedIndex = 0;
            else Feedback.Text = scan.files.Length == 0 ? "실행 파일이 없습니다. 다른 항목을 선택하세요."
                : $"실행 파일 {scan.files.Length:N0}개 중 하나를 선택하세요.";
        }
        catch (Exception ex)
        {
            if (generation == revision) Feedback.Text = Messages.Describe(Messages.Code(ex));
        }
        finally { if (generation == revision) Checking.Visibility = Visibility.Collapsed; }
    }

    void AppChanged(object sender, SelectionChangedEventArgs e)
    {
        Run.IsEnabled = source.Length > 0 && Executable.Length > 0;
        Apps.ToolTip = Executable;
        if (Run.IsEnabled) Feedback.Text = mock ? "선택한 파일로 전송과 실행을 모의합니다."
            : "전송 범위와 실행 파일을 확인한 뒤 실행하세요. 게스트에서 프로그램이 시작됩니다.";
    }

    void RunClick(object sender, RoutedEventArgs e)
    {
        if (Run.IsEnabled && Executable.Length > 0) DialogResult = true;
    }
}
