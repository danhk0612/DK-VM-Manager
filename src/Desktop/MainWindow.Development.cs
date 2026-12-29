using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DK.Vm.Desktop;

public partial class MainWindow
{
    readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly Dictionary<string, (Stopwatch Clock, string Label)> localSteps = [];
    bool readingProgress;

    Profile? DropTarget(DragEventArgs e)
    {
        var node = e.OriginalSource as DependencyObject;
        if (ParentOf<DataGridRow>(node)?.Item is VmRow row) return row.Value;
        if (ParentOf<TreeViewItem>(node)?.Tag is VmRow tree) return tree.Value;
        if (ParentOf<DataGrid>(node) != null || ParentOf<TreeView>(node) != null ||
            ParentOf<TextBox>(node) != null) return null;
        return Selected;
    }

    void BuildDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DropTarget(e) is { } p && !closePending && !pending.ContainsKey(p.Id) &&
            (Db.Mock || p.FromCodex) && QuickDialog.DroppedPath(e.Data) != null
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void BuildDropped(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        if (DropTarget(e) is not { } p || closePending || pending.ContainsKey(p.Id) ||
            QuickDialog.DroppedPath(e.Data) is not { } path) return;
        if (!_executing.Add(("quick", p.Id))) return;
        try
        {
            if (Selected?.Id != p.Id)
            {
                ResetFilterClick(this, new());
                Machines.SelectedItem = _rows.FirstOrDefault(x => x.Value.Id == p.Id);
            }
            if (Selected?.Id == p.Id && Available("quick")) await QuickAsync(p, path);
        }
        catch (Exception ex) { ShowProblem("빠른 실행", Messages.Code(ex)); }
        finally
        {
            _executing.Remove(("quick", p.Id));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            if (closePending && pending.Count == 0 && IsVisible) await Dispatcher.InvokeAsync(Close);
        }
    }

    async Task QuickAsync(Profile p, string? path = null)
    {
        var dialog = new QuickDialog(p, Db.Mock, path) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await DevelopmentAsync(p, new("run", p.Id, dialog.PackagePath, dialog.Executable));
    }

    async Task DevelopmentAsync(Profile p, DevRequest request)
    {
        string label = request.Action switch
        {
            "start" => "시작 또는 재개", "stop" => "정상 종료", "suspend" => "일시 중지",
            "prepare" => "테스트 준비", "observe" => "전원 상태 확인", _ => "빠른 실행"
        };
        if (!Db.Mock && request.Action is "stop" or "suspend")
        {
            string note = request.Action == "stop" ? "저장하지 않은 작업이 사라질 수 있습니다. 게스트의 작업을 저장했는지 확인하세요."
                : "가상 머신의 실행이 일시 중지됩니다. 다른 작업이 없는지 확인하세요.";
            if (MessageBox.Show(this, $"{p.Name}\n{p.Vmx}\n\n{note}\n\n{label}할까요?", label,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        using var cts = new CancellationTokenSource();
        if (!pending.TryAdd(p.Id, cts)) throw new VmException("BUSY");
        var clock = Stopwatch.StartNew();
        void Step(string step)
        {
            if (!pending.TryGetValue(p.Id, out var current) || current != cts) return;
            localSteps[p.Id] = (clock, step);
            Status($"{p.Name} · {step}");
            if (Selected?.Id == p.Id) DisplayStep($"{step} · {clock.Elapsed:mm\\:ss}");
        }
        var progress = new Progress<string>(Step);
        string status = "";
        string? error = null;
        var dev = new Development(Db);
        try
        {
            Step("작업 대기 중");
            await queue.Run(p.Id, async ct =>
            {
                var current = Db.Get(p.Id);
                if (!current.SameTarget(p) || current.Development != p.Development) throw new VmException("STALE");
                var result = await dev.Execute(request with { Expected = p }, Caller.Desktop, ct, progress);
                bool confirmed = false;
                try
                {
                    if (!result.Ok) error = result.Code;
                    else if (request.Action == "run")
                    {
                        Step("실행 결과 확인 중");
                        var session = new TestSession(this, Db, p, result, "", ct);
                        status = await session.Observe();
                        confirmed = session.Confirmed;
                    }
                    else status = request.Action switch
                    {
                        "start" => "시작했습니다. 로그인 상태는 연결 검사로 확인하세요.",
                        "stop" => "정상 종료했습니다.",
                        "suspend" => "일시 중지했습니다.",
                        "prepare" => "게스트에서 테스트할 준비가 됐습니다.",
                        _ when result.Evidence is VmState vm => "전원 상태 · " + new VmRow(p with { State = vm }).PowerText,
                        _ => "전원을 확인했습니다."
                    };
                }
                catch (Exception ex) { error = Messages.Code(ex); }
                finally
                {
                    if (result.LeaseId != "")
                    {
                        Step(confirmed && !ct.IsCancellationRequested ? "실행 결과 및 시험 자료 정리 중" : "사용권 반환 중");
                        var end = await EndQuickSessionAsync(Db, p, result, confirmed, ct);
                        if (!end.Ok) error = end.Code;
                        else if (end.Evidence != null)
                        {
                            var details = JsonSerializer.SerializeToElement(end.Evidence, Data.Json);
                            if (details.TryGetProperty("cleanup", out var cleanup) && cleanup.GetString() != "OK")
                                status = "사용권을 반환했습니다. 시험 자료를 유지합니다. " + Messages.Describe(cleanup.GetString() ?? "");
                            else if (details.TryGetProperty("shutdown", out var shutdown) && shutdown.GetString() != "SKIPPED")
                                status = shutdown.GetString() == "OK" ? "시험 자료를 정리하고 VM을 정상 종료했습니다."
                                    : "VM 종료 상태를 확인하세요. " + Messages.Describe(shutdown.GetString() ?? "");
                        }
                        else status += " 사용권을 반환하고 게스트와 시험 자료를 유지했습니다.";
                        if (end.HistoryWarning) status += " 기록과 정리 상태를 확인하세요.";
                    }
                }
                return true;
            }, cts.Token);
        }
        finally
        {
            pending.Remove(p.Id);
            localSteps.Remove(p.Id);
            if (Selected?.Id == p.Id) DisplayStep("");
            runningPaths = null;
            Status($"{p.Name} · {status}");
            await ReloadAsync();
        }
        if (error != null) ShowProblem(label, error);
    }

    static async Task<Reply> EndQuickSessionAsync(Catalog db, Profile p, Reply result, bool confirmed, CancellationToken ct)
    {
        // Returning the lease must still work when the observation token has already been cancelled.
        Task<Reply> Release() => new Operations(db).Invoke(new("release", p.Id, result.LeaseId, result.RunId), Caller.Desktop);
        if (!confirmed || !result.Ok || ct.IsCancellationRequested) return await Release();

        var end = await new Development(db).Execute(new("finish", p.Id, LeaseId: result.LeaseId, RunId: result.RunId),
            Caller.Desktop, ct);
        if (end.Ok) return end;
        // Cancellation can also win the race with dispatch, before finish takes ownership.
        var released = await Release();
        return released.Ok ? end : released;
    }

    async Task PruneDevelopmentAsync(Profile p)
    {
        if (p.Development is not { } settings) throw new VmException("NO_DEFAULT");
        if (MessageBox.Show(this,
            $"{p.Name} · 보관 기간 {settings.KeepDays}일 · 한도 {settings.MaxMiB:N0} MiB\n\n" +
            "보관 정책에 따라 이 앱이 만든 성공한 작업의 오래된 결과를 정리합니다. 삭제한 파일은 복원할 수 없습니다. 계속할까요?",
            "개발 자료 정리", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var dev = new Development(Db);
        if (dev.Settings != settings) throw new VmException("STALE");
        long bytes = await Task.Run(() => dev.Prune(p));
        Status(bytes == 0 ? "보관 정책에 따라 정리할 자료가 없습니다." : $"개발 자료 {bytes:N0}바이트를 정리했습니다.");
    }

    void DisplayStep(string text)
    {
        ProgressText.Text = text;
        ProgressLink.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        ProgressLink.ToolTip = $"{text}\n작업 기록과 복구 옵션 보기";
    }

    async Task ReadProgressAsync()
    {
        if (readingProgress || closePending || !IsVisible || WindowState == WindowState.Minimized || Selected is not { } p) return;
        if (localSteps.TryGetValue(p.Id, out var work))
        {
            DisplayStep($"{work.Label} · {work.Clock.Elapsed:mm\\:ss}");
            return;
        }
        if (pending.ContainsKey(p.Id)) return;
        readingProgress = true;
        try
        {
            var text = await Task.Run(() =>
            {
                var step = new Development(Db).Progress(p);
                bool recent = step != null && DateTimeOffset.UtcNow - step.Updated < TimeSpan.FromSeconds(12);
                var lease = LeaseGuard.Peek(Db, p);
                if (lease == null) return recent ? step!.Step : "";
                if (lease.Uncertain || lease.Expires <= DateTimeOffset.UtcNow ||
                    lease.Caller != Caller.Cli && !LeaseGuard.Alive(lease)) return "이전 작업 확인 필요";
                if (step?.RunId == lease.RunId) return step.Step;
                return lease.Caller switch { Caller.Mcp => "Codex 작업 중", Caller.Cli => "CLI 작업 중", _ => "관리 앱 작업 중" };
            });
            if (IsVisible && Selected?.SameTarget(p) == true && !pending.ContainsKey(p.Id)) DisplayStep(text);
        }
        catch
        {
            if (IsVisible && Selected?.Id == p.Id && !pending.ContainsKey(p.Id)) DisplayStep("작업 상태 확인 필요");
        }
        finally { readingProgress = false; }
    }
}
