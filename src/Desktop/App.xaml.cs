using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

public partial class App : Application
{
    public static string CliPath => Path.Combine(AppContext.BaseDirectory, "cli", "dkvm.exe");
    public static bool Demo { get; private set; }
    public static int SampleCount { get; private set; } = 12;
    public static Catalog Database { get; private set; } = null!;

    // In the test guest a button sometimes kept stale glyphs until the next full redraw.
    // Scope the WPF preference to this process in a VMware guest. No system setting changes.
    private static void ConfigureGuestRendering()
    {
        try
        {
            using var tools = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VMTools", writable: false);
            if (tools != null) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // The default renderer is sufficient when the guest cannot be identified.
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        ConfigureGuestRendering();
        base.OnStartup(e);
        Demo = e.Args is ["--demo"] or ["--demo", _];
        if (e.Args.Length > 0 && !Demo || e.Args.Length == 2 &&
            (!int.TryParse(e.Args[1], out var count) || count is < 0 or > 500))
        {
            MessageBox.Show("사용법  DK-VM-Manager.exe [--demo [0~500]]", "DK-VM-Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }
        if (e.Args.Length == 2) SampleCount = int.Parse(e.Args[1]);
        try
        {
            Database = Demo && e.Args.Length == 2
                ? Catalog.Demo(SampleCount)
                : Catalog.Open(Demo);
            Preferences.Apply(Preferences.Load(Database.Root).Theme);
            var main = new MainWindow();
            MainWindow = main;
            main.Loaded += main.LoadProfiles;
            main.Show();
        }
        catch
        {
            MessageBox.Show("관리 화면을 열 수 없습니다. 사용자 설정 폴더의 경로와 권한을 확인하세요.", "DK-VM-Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
