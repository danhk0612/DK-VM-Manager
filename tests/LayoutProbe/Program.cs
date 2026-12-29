using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

internal static class LayoutProgram
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateDirectory(string path, nint securityAttributes);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is not ["--guest-layout", var id] || !Data.IsId(id)) return 64;
        try
        {
            // A normal workstation must not run this probe by accident.
            using var tools = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VMTools");
            if (tools == null) return 65;
            string output = LocalPath.Below(AppContext.BaseDirectory, "Layout-" + id);
            if (!CreateDirectory(output, 0)) return 66;
            var app = new App { Output = output };
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return app.Run();
        }
        catch { return 67; }
    }
}

internal sealed record Target(string Id, int Width, int Height, int Percent)
{
    public double Scale => Percent / 100d;
    public double Dpi => Scale * 96;
    public double WidthDip => Width / Scale;
    public double HeightDip => Height / Scale;
}

internal sealed record Finding(string Kind, string Control, double[] BoundsDip, double[]? ExpectedDip = null);
internal sealed class Sample(Target target, string scene)
{
    public Target Target { get; } = target;
    public string Scene { get; } = scene;
    public string Image => Target.Id + "-" + Scene + ".png";
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public double WidthDip { get; set; }
    public double HeightDip { get; set; }
    public double RootDpi { get; set; }
    public double ContentDpi { get; set; }
    public double PngDpi { get; set; }
    public int ButtonCount { get; set; }
    public int LabelCount { get; set; }
    public int VisibleRows { get; set; }
    public int EllipsisCount { get; set; }
    public int ScrollExclusions { get; set; }
    public List<Finding> Findings { get; } = [];
    public long DurationMs { get; set; }
    public string Stage { get; set; } = "construct";
    public string? Error { get; set; }
    public string Status => Error != null ? "ERROR" : Findings.Count > 0 ? "REVIEW" : "PASS";
}

// Test-only replacement for App.xaml.cs. No product startup, saved settings, or CLI invocation.
public partial class App : Application
{
    public static string CliPath => LocalPath.Below(Database.Root, @"sample\dkvm.exe");
    public static int SampleCount => 12;
    public static bool Demo => true;
    public static Catalog Database { get; private set; } = null!;
    public string Output { get; init; } = "";

    private static readonly Target[] Matrix =
    [
        new("D1", 1366, 768, 100), new("D2", 1920, 1080, 100), new("D3", 1920, 1080, 125),
        new("D4", 2560, 1440, 125), new("D5", 3840, 2160, 150), new("D6", 3840, 2160, 200)
    ];

    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    protected override async void OnStartup(StartupEventArgs e)
    {
        int exit = 2;
        try
        {
            base.OnStartup(e);
            Database = new Catalog(LocalPath.Below(Output, "fixture"), mock: true);
            Database.Seed(SampleCount);
            // Non-executable text files exercise discovery and settings preview. Never launch these.
            Directory.CreateDirectory(Path.GetDirectoryName(CliPath)!);
            File.WriteAllText(CliPath, "fixture");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(CliPath)!, "검사용 앱.exe"), "fixture");
            var profiles = Database.All();
            var guest = new { width = GetSystemMetrics(0), height = GetSystemMetrics(1),
                systemDpi = GetDpiForSystem(), highContrast = SystemParameters.HighContrast };
            var samples = new List<Sample>();
            using var summary = new StreamWriter(Create("summary.csv"), new UTF8Encoding(true)) { AutoFlush = true };
            summary.WriteLine("Target,Scene,Mode,WidthDip,HeightDip,Dpi,WidthPx,HeightPx,Buttons,Labels,Rows,Ellipses,ScrollExcluded,Findings,Status,Stage,DurationMs");
            foreach (var target in Matrix)
            foreach (string scene in Scenes.Names)
            {
                var sample = new Sample(target, scene);
                var timer = Stopwatch.StartNew();
                try
                {
                    await Scenes.Render(this, sample, profiles);
                    sample.Stage = "finished";
                }
                catch (Exception ex) { sample.Error = ex.GetBaseException().GetType().Name; }
                sample.DurationMs = timer.ElapsedMilliseconds;
                samples.Add(sample);
                summary.WriteLine(string.Join(',', target.Id, scene, "WPF_SIMULATED",
                    sample.WidthDip.ToString("F2", CultureInfo.InvariantCulture), sample.HeightDip.ToString("F2", CultureInfo.InvariantCulture),
                    target.Dpi, sample.PixelWidth, sample.PixelHeight, sample.ButtonCount, sample.LabelCount, sample.VisibleRows,
                    sample.EllipsisCount, sample.ScrollExclusions, sample.Findings.Count, sample.Status, sample.Stage, sample.DurationMs));
            }
            exit = samples.Any(s => s.Error != null) ? 2 : samples.Any(s => s.Findings.Count != 0) ? 1 : 0;
            var workflow = await Workflow.Exercise(profiles);
            if (exit == 0 && workflow.Any(check => !check.Passed)) exit = 1;
            Report(new { mode = "WPF_SIMULATED", guest, exit, samples, workflow });
        }
        catch (Exception ex)
        {
            exit = 2;
            try { Report(new { mode = "WPF_SIMULATED", exit, error = ex.GetBaseException().GetType().Name }); }
            catch (IOException) { }
        }
        finally { Shutdown(exit); }
    }

    public FileStream Create(string name) => new(LocalPath.Below(Output, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);

    private void Report(object value)
    {
        using (var stream = Create("report.pending")) JsonSerializer.Serialize(stream, value, Data.Json);
        File.Move(LocalPath.Below(Output, "report.pending"), LocalPath.Below(Output, "report.json"));
    }
}
