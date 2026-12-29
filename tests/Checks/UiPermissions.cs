using DK.Vm;

internal static partial class Checks
{
    static async Task UiPermissions(string temp)
    {
        var db = new Catalog(Path.Combine(temp, "ui-input"), true);
        db.Seed(1);
        var p = db.All().Single();
        var service = new Operations(db);
        string name = p.Projects.Single().Name;
        const Access execution = Access.Read | Access.Deploy | Access.Launch;
        Reject(() => db.SetAccess(p, Access.Read | (Access)128), "NOT_ALLOWED");
        Reject(() => db.SetAccess(p with { Encrypted = !p.Encrypted }, Access.Read), "STALE");
        Reject(() => db.SetAccess(p with { FromCodex = !p.FromCodex }, Access.Read), "STALE");
        Assert(db.Get(p.Id).Ai == Access.None, "암호화 및 참조 방식이 바뀐 프로필의 이전 권한 창으로 확대 금지");
        Reject(() => db.SetAccess(p, Access.Input | execution), "NOT_ALLOWED");
        Reject(() => db.SetAccess(p, Access.Inspect | Access.Read | Access.Deploy), "NOT_ALLOWED");
        db.SetAccess(p, execution | Access.Inspect);
        Task<Reply> Call(Request r) => service.Invoke(r, Caller.Mcp);
        var claim = await Call(new("acquire", p.Id, Project: name));
        Request Step(string op, UiCommand? ui = null) =>
            new(op, p.Id, claim.LeaseId, claim.RunId, name, name, Ui: ui);
        async Task Launch()
        {
            Assert(claim.Ok && (await Call(Step("deploy"))).Ok && (await Call(Step("launch"))).Ok, "입력 시험용 모의 앱 시작");
            Assert((await Call(Step("inspect"))).Ok, "허용한 작업과 앱의 UI 요소 조회");
        }
        Assert((await Call(Step("inspect"))).Code == "INVALID_STAGE", "앱 시작 전 UI 조회 거절");
        await Launch();
        Assert((await Call(Step("click", new("SampleButton")))).Code == "NOT_ALLOWED", "조회 허용 시에도 입력 권한은 별도");
        Reject(() => db.SetAccess(db.Get(p.Id), execution | Access.Inspect | Access.Input), "BUSY");
        Assert((await Call(Step("release"))).Ok, "조회 전용 사용권 반환");
        db.SetAccess(db.Get(p.Id), execution | Access.Inspect | Access.Input);
        claim = await Call(new("acquire", p.Id, Project: name));
        Assert((await Call(Step("deploy"))).Ok && (await Call(Step("launch"))).Ok, "두 번째 모의 실행");
        Assert((await Call(Step("click", new("SampleButton")))).Code == "TARGET_CHANGED", "과거 창 정보 재사용 거부");
        var inspected = await Call(Step("inspect"));
        Assert(inspected.Ok && inspected.Evidence is UiEvidence { Mock: true } frame &&
            frame.Items.Count(x => x.Focused && x.Enabled) == 1, "현재 실행의 요소와 포커스 상태 구분");
        string cache = LocalPath.Below(db.Root, $@"runs\{p.Id}\{claim.RunId}\ui-frame.json");
        var current = Disk.Read<UiFrame?>(cache, null)!;
        foreach (var invalid in new[] {
            new UiItem[] { new("ControlType.Edit", "SampleEdit", true, false) },
            [new("ControlType.Edit", "SampleEdit", false, true)],
            [new("ControlType.Edit", "SampleEdit", true, true), new("ControlType.Edit", "SampleEdit", true, true)]
        })
        {
            Disk.Write(cache, current with { Items = invalid });
            Assert((await Call(Step("type", new("SampleEdit", "text")))).Code == "TARGET_CHANGED",
                "포커스 상실·비활성·중복 ID 거부");
        }
        Assert((await Call(Step("inspect"))).Ok, "창 재조회 후 선택 상태 갱신");
        Assert((await Call(Step("click", new("SampleEdit")))).Code == "TARGET_CHANGED", "편집 칸을 버튼처럼 사용할 수 없음");
        Assert((await Call(Step("type", new("SampleButton", "test")))).Code == "TARGET_CHANGED", "버튼에 문자열 입력 거절");
        Assert((await Call(Step("click", new("../foreign")))).Code == "TARGET_CHANGED", "허용된 요소만 선택");
        const string marker = "SYNTHETIC_INPUT_dk4381";
        foreach (string invalid in new[] { "", marker + "\n", marker + "\t", marker + "\u200b", marker + "\u2028", new string('a', 129) })
            Assert((await Call(Step("type", new("SampleEdit", invalid)))).Code == "BAD_REQUEST", "제어 문자 또는 잘못된 길이 거절");
        Assert((await Call(Step("type", new("SampleEdit", "한글 " + marker)))).Ok, "모의 창 일반 편집칸 문자열");
        Assert((await Call(Step("type", new("SampleEdit", marker)))).Code == "TARGET_CHANGED", "같은 화면 정보로 문자열 중복 입력 거절");
        Assert((await Call(Step("inspect"))).Ok, "다음 입력 전 다시 조회");
        Assert((await Call(Step("key", new("SampleEdit", Key: "Alt+Tab")))).Code == "BAD_REQUEST", "창 전환 조합키 거절");
        Assert((await Call(Step("key", new("SampleEdit", Key: "Escape")))).Ok, "허용한 가상 키 요청");
        Assert((await Call(Step("click", new("SampleButton")))).Code == "TARGET_CHANGED", "키 전송 후 버튼 재조회 필요");
        Assert((await Call(Step("inspect"))).Ok, "실패할 조회 직전 정상 조회");
        using (var abort = new CancellationTokenSource())
        {
            abort.Cancel();
            try
            {
                var lease = new History(db).Inspect(p)!;
                await GuestWindow.Run(db, p, p.Projects.Single(), lease, Path.GetDirectoryName(cache)!,
                    Step("inspect"), abort.Token);
                throw new Exception("expected cancellation");
            }
            catch (OperationCanceledException) { }
        }
        Assert((await Call(Step("click", new("SampleButton")))).Code == "TARGET_CHANGED", "조회 도중 취소 시 오래된 요소 사용 거절");
        Assert((await Call(Step("inspect"))).Ok, "취소될 입력의 대상 다시 조회");
        try
        {
            var lease = new History(db).Inspect(p)!;
            await GuestWindow.Run(db, p, p.Projects.Single(), lease, Path.GetDirectoryName(cache)!,
                Step("click", new("SampleButton")), new CancellationToken(true));
            throw new Exception("expected pre-dispatch cancellation");
        }
        catch (OperationCanceledException ex)
        {
            Assert(GuestWindow.BlockedBeforeInput(ex) && !GuestWindow.BlockedBeforeInput(new OperationCanceledException()),
                "전송 전 취소만 확실한 미전송으로 판정");
        }
        Assert((await Call(Step("click", new("SampleButton")))).Code == "TARGET_CHANGED", "전송 전 취소 후에도 새 조회 필요");
        Assert(new[] { "BUSY", "AUTH_FAILED", "SESSION_LOCKED", "SESSION_UNKNOWN", "TARGET_CHANGED" }
            .All(GuestWindow.BlockedBeforeInput), "입력 전 차단은 사용권 반환 가능");
        Assert(new[] { "INPUT_UNCERTAIN", "TIMEOUT", "BRIDGE_FAILED", "GUEST_STEP_FAILED", "CANCELLED" }
            .All(code => !GuestWindow.BlockedBeforeInput(code)), "부분 입력과 불확정은 재전송 차단");
        db.SetAccess(db.Get(p.Id), Access.None);
        Assert((await Call(Step("inspect"))).Code == "NOT_ALLOWED" &&
            (await Call(Step("type", new("SampleEdit", marker)))).Code == "NOT_ALLOWED", "활성 세션에서 권한 철회 적용");
        Assert((await Call(Step("release"))).Ok, "권한 철회 후 자기 작업 반환");
        var files = Directory.EnumerateFiles(db.Root, "*.json", SearchOption.AllDirectories).ToArray();
        Assert(files.Length > 10 && files.All(f => !File.ReadAllText(f).Contains(marker, StringComparison.Ordinal)),
            "프로필·화면 정보·작업 기록에서 입력 내용 제외");
        var history = new History(db);
        Assert(history.Read(p.Id).Any(x => x.Action == "type" && x.Code == "OK" && x.Detail == "INPUT_REQUESTED") &&
            history.Read(p.Id).Any(x => x.Action == "click" && x.Code == "TARGET_CHANGED"), "입력 내용 없이 성공 및 거부 이유 조회");
        Assert(history.Inspect(p) == null, "입력 시험 사용권 정리");
    }
}
