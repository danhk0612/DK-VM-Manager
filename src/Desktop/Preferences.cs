using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

internal sealed record Preferences(string Theme = "시스템", int RetentionMb = 500)
{
    public static Preferences Load(string root) => Disk.Read(Path.Combine(root, "settings.json"), new Preferences());

    // .NET 10 exposes runtime changes via the experimental WPF0001 API.
#pragma warning disable WPF0001
    public static void Apply(string theme) => Application.Current.ThemeMode =
        SystemParameters.HighContrast ? ThemeMode.System : theme switch
        {
            "밝게" => ThemeMode.Light, "어둡게" => ThemeMode.Dark, _ => ThemeMode.System
        };
#pragma warning restore WPF0001
}

internal static class Forms
{
    public static Button Button(string label, RoutedEventHandler click)
    {
        var b = new Button { Content = label, Style = (Style)Application.Current.FindResource("FormButton") };
        b.Click += click;
        return b;
    }

    public static Window Dialog(Window owner, string title, StackPanel body, double width = 450)
    {
        var dialog = new Window
        {
            Owner = owner, Title = title, Width = width, MinWidth = 350, SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(280, SystemParameters.WorkArea.Height - 80),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        body.Margin = new Thickness(18);
        return dialog;
    }

    public static TextBlock Note(string value) => new()
    {
        Text = value, Style = (Style)Application.Current.FindResource("Hint")
    };

    public static string? Rename(Window owner, string current)
    {
        var body = new StackPanel();
        var w = Dialog(owner, "이름 변경", body);
        var field = new TextBox { Text = current, MaxLength = 200 };
        body.Children.Add(new Label { Content = "표시 이름(_N)", Target = field });
        body.Children.Add(field);
        body.Children.Add(Note("표시 이름만 바뀝니다. VM 파일은 유지됩니다."));
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var save = Button("변경", (_, _) => { if (!string.IsNullOrWhiteSpace(field.Text)) w.DialogResult = true; });
        save.IsDefault = true;
        var cancel = Button("취소", (_, _) => w.DialogResult = false);
        cancel.IsCancel = true;
        row.Children.Add(save); row.Children.Add(cancel);
        body.Children.Add(row);
        w.Loaded += (_, _) => { field.Focus(); field.SelectAll(); };
        return w.ShowDialog() == true ? field.Text.Trim() : null;
    }

    public static void Settings(Window owner, string root)
    {
        var prefs = Preferences.Load(root);
        var body = new StackPanel();
        var w = Dialog(owner, "설정", body);
        var theme = new ComboBox { ItemsSource = new[] { "시스템", "밝게", "어둡게" }, SelectedItem = prefs.Theme };
        body.Children.Add(new Label { Content = "화면 테마(_T)", Target = theme });
        body.Children.Add(theme);
        body.Children.Add(Note("Windows 고대비 설정이 우선합니다."));
        var size = new TextBox { Text = prefs.RetentionMb.ToString(), MaxLength = 5 };
        body.Children.Add(new Label { Content = "결과 보관 용량(_M) · 50~50,000 MB", Target = size });
        body.Children.Add(size);
        var info = Note("앱에서 생성한 오래된 결과만 정리합니다. 기존 CodexVM 파일은 유지됩니다.");
        body.Children.Add(info);
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var apply = Button("저장", (_, _) =>
        {
            if (!int.TryParse(size.Text, out int mb) || mb is < 50 or > 50000)
            {
                info.Text = "50에서 50,000 사이의 숫자를 입력하세요.";
                return;
            }
            var next = new Preferences(theme.SelectedItem as string ?? "시스템", mb);
            try
            {
                Disk.Write(Path.Combine(root, "settings.json"), next);
                Preferences.Apply(next.Theme);
                w.DialogResult = true;
            }
            catch { info.Text = "설정을 저장할 수 없습니다. 폴더 권한을 확인하세요."; }
        });
        apply.IsDefault = true;
        row.Children.Add(apply);
        var cancel = Button("취소", (_, _) => w.DialogResult = false);
        cancel.IsCancel = true;
        row.Children.Add(cancel);
        body.Children.Add(row);
        w.ShowDialog();
    }
}
