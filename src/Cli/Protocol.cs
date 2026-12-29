using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DK.Vm.Cli;

internal static class Protocol
{
    public static async Task Serve(Catalog db, CancellationToken ct, ITransport? transport = null)
    {
        var service = new Operations(db);
        var allowed = db.All().Where(p => p.Ai.HasFlag(Access.Read)).ToArray();
        bool Supports(string action) => (db.Mock || VMwareBackend.Enabled(action)) &&
            allowed.Any(p => (db.Mock || !GuestWindow.IsUiAction(action) || p.FromCodex) && Operations.Permitted(p, Caller.Mcp, action));
        var options = new McpServerOptions
        {
            ServerInfo = new() { Name = "dk_vm_manager", Version = CommandLine.Version },
            ToolCollection = []
        };
        void Add(string name, string description, Delegate handler) =>
            options.ToolCollection.Add(McpServerTool.Create(handler, new() { Name = name, Description = description }));

        static CallToolResult Format(Reply reply)
        {
            var json = JsonSerializer.Serialize(reply, Data.Json);
            return new CallToolResult
            {
                IsError = !reply.Ok,
                Content = reply.Picture == null
                    ? [new TextContentBlock { Text = json }]
                    : [new TextContentBlock { Text = json }, ImageContentBlock.FromBytes(reply.Picture, "image/png")]
            };
        }
        async Task<CallToolResult> Call(Request request, CancellationToken token) =>
            Format(await service.Invoke(request, Caller.Mcp, token));

        var dev = new Development(db);
        if (dev.Available)
        {
            async Task<CallToolResult> Quick(DevRequest request, CancellationToken token, string power = "") =>
                Format(await CommandLine.Develop(dev, request, Caller.Mcp, power, token));

            const string source = "vm_session에서 확인한 전송함 안의 폴더·EXE·ZIP 상대경로를 source로 지정합니다. SELECT_APP이면 application에 빌드 내 실행 파일 상대경로를 지정하세요.";
            const string finish = " 응답에 leaseId가 있으면 성공 여부와 관계없이 작업 종료 시 vm_finish를 호출하세요.";
            Add("vm_session", "기본 VM의 전송함, 최근 작업과 사용 상태를 확인합니다. 미완료 작업은 확인 없이 재실행하지 마세요.",
                (CancellationToken token, string vmId = "") => Quick(new("session", vmId), token));
            Add("vm_prepare", "기본 VM의 연결과 로그인 상태를 확인합니다. 자동 시작을 허용한 경우 꺼진 VM을 시작하고 준비를 기다립니다.",
                (CancellationToken token, string vmId = "") => Quick(new("prepare", vmId), token));
            Add("vm_run", source + " VM을 준비한 뒤 전송하고 실행을 요청합니다." + finish,
                (string source, CancellationToken token, string application = "", string vmId = "") =>
                    Quick(new("run", vmId, source, application), token));
            Add("vm_test", source + " 준비·전송·실행 후 앱 창과 게스트 화면을 확인합니다. 앱의 기능 결과는 별도로 검토하세요." + finish,
                (string source, CancellationToken token, string application = "", string vmId = "") =>
                    Quick(new("test", vmId, source, application), token));
            Add("vm_finish", "vm_run 또는 vm_test의 vmId·leaseId·runId로 사용권을 반환합니다. 설정에 따라 VM을 정상 종료할 수 있습니다. cleanup과 shutdown을 확인하세요.",
                (string vmId, string leaseId, string runId, CancellationToken token) =>
                    Quick(new("finish", vmId, LeaseId: leaseId, RunId: runId), token));
            Add("vm_power", "기본 VM 전원을 확인하거나 변경합니다. action은 observe(조회), start(시작), suspend(일시 중지), stop(정상 종료)만 가능합니다.",
                (string action, CancellationToken token, string vmId = "") => Quick(new("power", vmId), token, action));
        }

        Add("vm_list", "이 클라이언트에서 조회 가능한 VM만 나열합니다.",
            (CancellationToken token) => Call(new("list"), token));
        Add("vm_status", "등록한 VM의 상태, 마지막 확인 시각과 사용 여부를 반환합니다.",
            (string vmId, CancellationToken token) => Call(new("status", vmId), token));
        if (Supports("screenshot") || Supports("deploy") || Supports("collect"))
        {
            Add("vm_acquire", "VM 사용권과 작업 ID를 받습니다. 배포 시 등록한 프로젝트 이름이 필요합니다. 기존 runId를 지정하면 같은 프로젝트에서 전송에 성공한 작업의 영수증 회수만 가능합니다.",
                (string vmId, CancellationToken token, string project = "", string runId = "") =>
                    Call(new("acquire", vmId, Project: project, RunId: runId), token));
            Add("vm_renew", "현재 작업의 사용권을 갱신합니다.",
                (string vmId, string leaseId, CancellationToken token) => Call(new("renew", vmId, leaseId), token));
            Add("vm_release", "테스트가 끝난 VM의 사용권을 반환합니다.",
                (string vmId, string leaseId, CancellationToken token) => Call(new("release", vmId, leaseId), token));
        }
        if (Supports("deploy"))
            Add("vm_deploy", "획득 단계에 등록한 프로젝트의 산출물만 전송합니다.",
                (string vmId, string leaseId, string runId, string project, CancellationToken token) =>
                    Call(new("deploy", vmId, leaseId, runId, project), token));
        if (Supports("launch"))
            Add("vm_launch", "해당 프로젝트 이름을 appId로 지정합니다. 시작 요청과 준비 완료는 구분됩니다.",
                (string vmId, string leaseId, string runId, string appId, CancellationToken token) =>
                    Call(new("launch", vmId, leaseId, runId, AppId: appId), token));
        if (Supports("screenshot"))
            Add("vm_screenshot", "별도로 허용한 VM의 현재 화면을 PNG 이미지로 반환합니다.",
                (string vmId, string leaseId, string runId, CancellationToken token) =>
                    Call(new("screenshot", vmId, leaseId, runId), token));
        if (Supports("collect"))
            Add("vm_collect_logs", "지정한 작업의 전송 또는 시작 상태만 회수합니다.",
                (string vmId, string leaseId, string runId, CancellationToken token) =>
                    Call(new("collect", vmId, leaseId, runId), token));
        if (Supports("inspect"))
            Add("vm_inspect_ui", "실행한 앱의 전경 창에서 표시된 요소 ID, 형식, 활성 상태와 포커스를 확인합니다. 입력할 때마다 먼저 다시 조회하세요. 한 번의 조회로 한 번만 요청할 수 있습니다.",
                (string vmId, string leaseId, string runId, CancellationToken token) =>
                    Call(new("inspect", vmId, leaseId, runId), token));
        if (Supports("click"))
            Add("vm_click", "직전 vm_inspect_ui에서 확인된 버튼을 호출합니다. 이후 화면을 확인하세요.",
                (string vmId, string leaseId, string runId, string element, CancellationToken token) =>
                    Call(new("click", vmId, leaseId, runId, Ui: new(element)), token));
        if (Supports("type"))
            Add("vm_type", "vm_inspect_ui 직후 포커스가 있는 일반 편집칸에 한 줄만 입력합니다. 민감한 값은 금지합니다. 이후 화면을 확인하세요.",
                (string vmId, string leaseId, string runId, string element, string text, CancellationToken token) =>
                    Call(new("type", vmId, leaseId, runId, Ui: new(element, text)), token));
        if (Supports("key"))
            Add("vm_key", "vm_inspect_ui 직후 포커스가 있는 일반 편집칸에 Enter 또는 Escape를 보냅니다. 이후 화면을 확인하세요.",
                (string vmId, string leaseId, string runId, string element, string key, CancellationToken token) =>
                    Call(new("key", vmId, leaseId, runId, Ui: new(element, Key: key)), token));
        await using var server = McpServer.Create(transport ?? new StdioServerTransport(options), options);
        await server.RunAsync(ct);
    }

    public static async Task<Reply> Probe(string[] flags, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var phase = "MCP_START";
        try
        {
        var transport = new StdioClientTransport(new()
        {
            Command = Environment.ProcessPath!, Arguments = ["--mcp", .. flags], Name = "dk-vm-manager-local",
            InheritEnvironmentVariables = false, EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
        });
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2025-11-25" },
            cancellationToken: token);
        phase = "MCP_TOOLS";
        var list = await client.ListToolsAsync(cancellationToken: token);
        var names = list.Select(x => x.Name).Order().ToArray();
        if (!names.Contains("vm_list") || !names.Contains("vm_status")) return Reply.Failure("MCP_TOOLS");
        phase = "MCP_CALL";
        var result = await client.CallToolAsync("vm_list", cancellationToken: token);
        if (result.IsError == true || result.Content.SingleOrDefault() is not TextContentBlock text ||
            JsonSerializer.Deserialize<Reply>(text.Text, Data.Json)?.Ok != true) return Reply.Failure("MCP_CALL");
        return new Reply(true, "OK", Evidence: new { local = true, initialized = true, called = "vm_list", tools = names });
        }
        catch (OperationCanceledException) { return Reply.Failure("TIMEOUT"); }
        catch { return Reply.Failure(phase); }
    }
}
