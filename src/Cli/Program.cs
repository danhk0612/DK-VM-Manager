using System.Text;
using System.Text.Json;
using DK.Vm;

namespace DK.Vm.Cli;

internal static class CommandLine
{
    internal static string Version { get; } = typeof(CommandLine).Assembly.GetName().Version!.ToString(3);

    static readonly string Usage = $"""
        DK-VM-Manager CLI {Version}
        dkvm --mcp                  표준 입출력 MCP 서버
        dkvm --probe --json         별도 프로세스의 로컬 SDK 진단
        로컬 개발 모드 (기본 VM 사용)
        dkvm session [--vm ID]      전송함과 최근 작업, 점유 상태 조회
        dkvm prepare [--vm ID]      시작과 연결 준비
        dkvm run|test --source 전송함상대경로 [--app 상대경로] [--vm ID]
        dkvm finish --vm ID --lease ID --run ID
        dkvm power --action observe|start|suspend|stop [--vm ID]
        session에 표시된 전송함에 EXE, 폴더 또는 ZIP을 넣으세요. test는 실행 후 창과 화면도 확인합니다.
        예) dkvm test --source "내 앱.zip" --json
        응답에 leaseId가 있으면 작업을 마칠 때 해당 VM과 작업 ID로 finish를 호출하세요.

        개별 작업
        dkvm list [--json]
        dkvm status --vm ID
        dkvm acquire --vm ID [--project 이름 [--run 기존작업ID]]
        dkvm renew|release --vm ID --lease ID
        dkvm deploy|screenshot|collect --vm ID --lease ID --run ID
        dkvm launch --vm ID --lease ID --run ID --app 등록한프로젝트명
        --demo [0~500]    모의 환경만 사용. 관리 화면과 같은 수량을 지정하세요.
        --json    기계 판독용 단일 JSON 응답

        관리 화면에서 허용한 VM과 작업만 사용합니다. 입력에 비밀번호를 사용하지 마세요.
        acquire의 runId와 leaseId를 다음 작업에 사용하고 완료 시 release로 반환하세요.
        기존 작업 ID를 지정하면 같은 VM과 프로젝트의 전송 또는 시작 영수증만 회수할 수 있습니다.
        """;

    internal static async Task<int> Run(string[] args, Func<bool, Catalog> open)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (args is [] or ["--help"] or ["help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        Reply response;
        bool json = args.Contains("--json");
        try
        {
            var options = new Dictionary<string, string>();
            int? sampleCount = null;
            bool demo = false;
            for (int i = 1; i < args.Length; i++)
            {
                string key = args[i];
                if (key == "--json") continue;
                if (key == "--demo")
                {
                    if (demo) return Invalid();
                    demo = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                    {
                        if (!int.TryParse(args[++i], out var count) || count is < 0 or > 500) return Invalid();
                        sampleCount = count;
                    }
                    continue;
                }
                if (key is not ("--vm" or "--project" or "--lease" or "--run" or "--app" or "--instance" or "--source" or "--action") ||
                    ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--") ||
                    !options.TryAdd(key, args[i])) return Invalid();
            }
            string Get(string name) => options.GetValueOrDefault(name) ?? "";
            if (Get("--instance") != "" && (!demo || sampleCount != null || !Data.IsId(Get("--instance")))) return Invalid();
            var db = demo && Get("--instance") != ""
                ? new Catalog(Path.Combine(Path.GetTempPath(), "dk-vm-demo-" + Get("--instance")), true)
                : sampleCount.HasValue ? Catalog.Demo(sampleCount.Value) : open(demo);
            if (demo && Get("--instance") == "") db.Seed(sampleCount ?? 12);
            if (args[0] is "--mcp" or "--probe")
            {
                if (options.Keys.Any(k => k != "--instance")) return Invalid();
                if (args[0] == "--mcp")
                {
                    await Protocol.Serve(db, stop.Token);
                    return 0;
                }
                return Print(await Protocol.Probe(args.Skip(1).Where(a => a != "--json").ToArray(), stop.Token), json);
            }
            if (args[0] is "prepare" or "run" or "test" or "finish" or "power" or "session")
            {
                bool Accept(string key) => key is "--vm" or "--instance" || args[0] switch
                {
                    "run" or "test" => key is "--source" or "--app",
                    "finish" => key is "--lease" or "--run",
                    "power" => key == "--action",
                    _ => false
                };
                if (options.Keys.Any(k => !Accept(k))) return Invalid();
                var request = new DevRequest(args[0], Get("--vm"), Get("--source"), Get("--app"), Get("--lease"), Get("--run"));
                return Print(await Develop(new Development(db), request, Caller.Cli, Get("--action"), stop.Token), json, development: true);
            }
            if (options.ContainsKey("--source") || options.ContainsKey("--action") ||
                args[0] is not ("list" or "status" or "acquire" or "renew" or "release" or "launch" or "deploy" or "collect" or "screenshot"))
                return Invalid();
            if (args[0] != "list" && !Data.IsId(Get("--vm"))) return Invalid();
            var r = new Request(args[0], Get("--vm"), Get("--lease"), Get("--run"), Get("--project"), Get("--app"));
            response = await new Operations(db).Invoke(r, Caller.Cli, stop.Token);
        }
        catch (Exception) when (args[0] == "--mcp") { return stop.IsCancellationRequested ? 0 : 1; }
        catch (Exception ex) { response = Reply.Failure(Messages.Code(ex)); }
        return Print(response, json);

        int Invalid() => Print(Reply.Failure("BAD_REQUEST"), json);
    }

    internal static async Task<Reply> Develop(Development dev, DevRequest request, Caller caller,
        string power, CancellationToken token)
    {
        if ((request.VmId != "" && !Data.IsId(request.VmId)) ||
            (request.Action is "run" or "test" && (string.IsNullOrWhiteSpace(request.Source) || request.Application is null)) ||
            (request.Action == "finish" && (!Data.IsId(request.VmId) || !Data.IsId(request.LeaseId) || !Data.IsId(request.RunId))))
            return Reply.Failure("BAD_REQUEST");
        if (request.Action == "power")
        {
            if (power is not ("observe" or "start" or "suspend" or "stop")) return Reply.Failure("BAD_REQUEST");
            request = request with { Action = power };
        }
        return await dev.Execute(request, caller, token);
    }

    static int Print(Reply result, bool json, bool development = false)
    {
        if (json) Console.WriteLine(JsonSerializer.Serialize(result, Data.Json));
        else
        {
            if (!result.Ok)
                Console.Error.WriteLine($"{result.Code} · {(result.Code == "BAD_REQUEST" ? "인수가 올바르지 않습니다. dkvm --help를 확인하세요." : Messages.Describe(result.Code))}");
            else Console.WriteLine(result.Code);
            // A failed window check can still leave a running guest app and a lease to finish.
            if (result.Ok || development)
            {
                if (development && result.LeaseId.Length != 0) Console.WriteLine($"vmId = {result.VmId}");
                if (result.LeaseId.Length != 0) Console.WriteLine($"leaseId = {result.LeaseId}");
                if (result.RunId.Length != 0) Console.WriteLine($"runId = {result.RunId}");
                if (result.Evidence != null)
                    Console.WriteLine(JsonSerializer.Serialize(result.Evidence, new JsonSerializerOptions(Data.Json)
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    }));
            }
        }
        return result.Ok ? 0 : result.Code switch
        {
            "BAD_REQUEST" => 2, "NOT_ALLOWED" => 3, "BUSY" => 4, "TIMEOUT" => 5,
            "CANCELLED" => 6, "UNSUPPORTED" => 7, _ => 1
        };
    }
}
