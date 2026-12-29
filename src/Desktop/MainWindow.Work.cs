using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace DK.Vm.Desktop;

public partial class MainWindow
{
    async Task<string> TestMcpAsync(CancellationToken ct)
    {
        if (!File.Exists(App.CliPath)) return "TOOL_MISSING";
        var start = new ProcessStartInfo(App.CliPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "--probe", "--json" }
        };
        if (Db.Mock) start.ArgumentList.Add("--demo");
        if (Db.SampleSize is int count) start.ArgumentList.Add(count.ToString());
        using var proc = new Process { StartInfo = start };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (!proc.Start()) return "MCP_START";
            var output = proc.StandardOutput.ReadToEndAsync(limit.Token);
            var err = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            await proc.WaitForExitAsync(limit.Token);
            await err;
            return JsonSerializer.Deserialize<Reply>(await output, Data.Json)?.Code ?? "FAILED";
        }
        catch (OperationCanceledException)
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            if (ct.IsCancellationRequested) throw;
            return "TIMEOUT";
        }
        catch { return "FAILED"; }
    }

    Project? SelectProject(Profile profile, string action)
    {
        if (profile.Projects.Length == 0)
        {
            MessageBox.Show(this, "가상 머신 속성에서 프로젝트와 빌드 폴더를 먼저 등록하세요.", "프로젝트 선택");
            return null;
        }
        var body = new StackPanel();
        var dialog = Forms.Dialog(this, $"{profile.Name} · 작업 준비", body, 570);
        var picker = new ComboBox { ItemsSource = profile.Projects, DisplayMemberPath = nameof(Project.Name),
            SelectedItem = profile.Projects.FirstOrDefault(x => x.Default) ?? profile.Projects[0] };
        body.Children.Add(new Label { Content = "프로젝트(_P)", Target = picker });
        body.Children.Add(picker);
        var paths = Forms.Note("");
        body.Children.Add(paths);
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        string caption = action switch { "launch" => "전송 후 실행", "collect" => "최근 결과 가져오기", _ => "전송" };
        var run = Forms.Button(caption, (_, _) => dialog.DialogResult = true);
        void Show()
        {
            var p = (Project)picker.SelectedItem;
            paths.Text = $"\n보낼 폴더   {p.Folder}\n게스트 위치   {profile.GuestRoot}\\Apps\\새 작업 폴더\n" +
                (action == "launch" ? $"실행 파일   {p.Application}\n" : "") +
                (Db.Mock ? "\n모의 전송입니다. 실제 파일이나 VM에 접근하지 않습니다." :
                "\n폴더 전체를 전송합니다. 인증 파일이나 개인 자료가 포함되지 않았는지 확인하세요.");
            if (action == "collect") paths.Text = "선택한 프로젝트에서 마지막으로 전송에 성공한 작업의 결과를 확인합니다.";
            run.IsEnabled = action != "launch" || p.Application.Length > 0;
            if (!run.IsEnabled) paths.Text += "\n속성에서 실행할 프로그램을 등록하세요.";
        }
        picker.SelectionChanged += (_, _) => Show();
        Show();
        row.Children.Add(run);
        var cancel = Forms.Button("취소", (_, _) => dialog.DialogResult = false);
        cancel.IsCancel = true;
        row.Children.Add(cancel);
        body.Children.Add(row);
        return dialog.ShowDialog() == true ? picker.SelectedItem as Project : null;
    }

    async Task WorkAsync(Profile p, string action)
    {
        Project? project = null;
        if (action is "deploy" or "launch" or "collect")
        {
            project = SelectProject(p, action);
            if (project == null) return;
        }
        using var cts = new CancellationTokenSource();
        if (!pending.TryAdd(p.Id, cts)) throw new VmException("BUSY");
        try
        {
            var task = queue.Run(p.Id, async token =>
            {
                await ExecuteWork(p, action, project?.Name ?? "", token);
                return true;
            }, cts.Token);
            if (queue.Waiting > 0) Status($"{p.Name} · 작업 대기 중 ({queue.Waiting}건)");
            await task;
        }
        finally
        {
            pending.Remove(p.Id);
            await ReloadAsync();
            Report(Notice.Text, pending.Count, mcpStatus);
        }
    }

    async Task ExecuteWork(Profile p, string action, string name, CancellationToken token)
    {
        var ops = new Operations(Db);
        var step = "사용권 확인";
        var status = "";
        Reply? claim = null;
        try
        {
            Status($"{p.Name} · {step}");
            string prior = "";
            if (action == "collect")
            {
                var entries = await Task.Run(() => new History(Db).Read(p.Id), token);
                prior = entries.FirstOrDefault(x => x.Project == name && x.Action == "deploy" && x.Code == "OK")?.RunId
                    ?? throw new VmException("NO_RESULT");
            }
            claim = await ops.Invoke(new("acquire", p.Id, RunId: prior, Project: name, Expected: p), Caller.Desktop, token);
            if (!claim.Ok) throw new VmException(claim.Code);
            await ReloadAsync();
            async Task<Reply> Run(string code, string label)
            {
                step = label;
                Status($"{p.Name} · {step}");
                var result = await ops.Invoke(new(code, p.Id, claim.LeaseId, claim.RunId, name, name), Caller.Desktop, token);
                if (!result.Ok) throw new VmException(result.Code);
                return result;
            }
            if (action == "capture")
            {
                var result = await Run("screenshot", "화면 캡처");
                if (result.File != null && Selected?.SameTarget(p) == true) ShowCapture(result.File);
                status = Db.Mock ? "모의 이미지 수신 · 실제 VM 화면이 아닙니다." : "화면을 저장했습니다.";
            }
            else if (action == "snapshots")
            {
                var result = await Run("snapshots", "스냅샷 목록 조회");
                var info = JsonSerializer.SerializeToElement(result.Evidence, Data.Json).GetProperty("detail").GetString();
                var body = new StackPanel();
                var dialog = Forms.Dialog(this, $"{p.Name} · 스냅샷 목록", body, 520);
                body.Children.Add(Forms.Note(info ?? "스냅샷 없음"));
                var close = Forms.Button("닫기", (_, _) => dialog.Close());
                close.IsCancel = true;
                body.Children.Add(close);
                dialog.ShowDialog();
                status = "스냅샷 목록을 조회했습니다.";
            }
            else
            {
                if (action != "collect") await Run("deploy", "패키지 확인 및 전송");
                if (action == "launch")
                {
                    await Run("launch", "프로그램 시작 요청");
                    step = "실행 확인";
                    status = await new TestSession(this, Db, p, claim, name, token).Observe();
                }
                if (action == "collect") await Run("collect", "작업 결과 확인");
                if (action != "launch") status = action == "collect" ? "가장 최근 전송의 결과를 확인했습니다." : "전송을 완료했습니다.";
            }
        }
        catch (Exception e) { ShowProblem(step, Messages.Code(e)); }
        finally
        {
            if (claim?.Ok == true)
            {
                var release = await ops.Invoke(new("release", p.Id, claim.LeaseId), Caller.Desktop);
                if (!release.Ok) status = "작업 상태를 확인한 뒤 기록에서 사용권을 회수하세요. " + release.Code;
            }
            if (status.Length > 0) Status(p.Name + " · " + status);
        }
    }
}
