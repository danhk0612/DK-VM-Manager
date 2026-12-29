using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using DK.Vm;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

internal static class DevelopmentProbe
{
    public static async Task Test(string cli, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N");
        string temp = Path.Combine(Path.GetTempPath(), "dk-vm-demo-" + id);
        if (Directory.Exists(temp)) throw new IOException();
        var db = new Catalog(temp, true);
        string[] demo = ["--demo", "--instance", id];

        async Task<Reply> Cli(int exit, params string[] args)
        {
            var start = new ProcessStartInfo(cli)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args.Concat(demo).Append("--json")) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var read = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var json = await read;
            CheckPublicOutput(json);
            var value = JsonSerializer.Deserialize<Reply>(json, Data.Json);
            if (process.ExitCode != exit || value == null || value.Ok != (exit == 0) || (await errors).Length != 0)
                throw new InvalidDataException($"CLI {args[0]} / {process.ExitCode} / {value?.Code}");
            return value;
        }

        try
        {
            db.Seed(2);
            var vm = db.All()[0] with { Name = "PRIVATE_VM_NAME", Projects = [] };
            db.Save(vm, false);
            var dev = new Development(db);
            await Cli(2, "run");
            await Cli(2, "session", "--source", "invalid");
            await Cli(2, "power", "--action", "reset");
            await Cli(2, "finish", "--vm", vm.Id);
            await Cli(2, "list", "--action", "stop");
            await Cli(3, "run", "--source", "missing");
            db.SetAccess(db.Get(vm.Id), Development.All);
            var previous = (JsonElement)(await Cli(0, "--probe")).Evidence!;
            if (previous.GetProperty("tools").GetArrayLength() != 13)
                throw new InvalidDataException("old permissions enabled development tools");
            dev.Save(db.Get(vm.Id), new DevSettings(vm.Id, Enabled: true));
            if (!LocalPath.Plain(dev.Inbox).StartsWith(temp + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("demo inbox outside fixture");
            const string source = "한글 출력 #1";
            var folder = Directory.CreateDirectory(Path.Combine(dev.Inbox, source)).FullName;
            File.WriteAllText(Path.Combine(folder, "Demo.exe"), "mock only");
            File.WriteAllText(Path.Combine(folder, "Second.exe"), "mock only");
            ZipFile.CreateFromDirectory(folder, Path.Combine(dev.Inbox, "test.zip"));
            File.WriteAllText(Path.Combine(dev.Inbox, "Single.exe"), "mock only");
            await Cli(0, "session");
            await Cli(0, "power", "--action", "observe");
            await Cli(0, "prepare");
            foreach (string command in new[] { "run", "test" })
            {
                var claim = await Cli(0, command, "--source", source, "--app", "Demo.exe");
                AssertClaim(claim, vm);
                await Cli(0, "finish", "--vm", vm.Id, "--lease", claim.LeaseId, "--run", claim.RunId);
            }
            Console.WriteLine("PASS development CLI / default VM / no projects / 6 commands / invalid options denied");

            var transport = new StdioClientTransport(new()
            {
                Command = cli, Arguments = ["--mcp", .. demo], Name = "dk-vm-development",
                InheritEnvironmentVariables = false,
                EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
            });
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            if (client.ServerInfo is not { Name: "dk_vm_manager", Version: "0.2.0" } ||
                !tools.Select(t => t.Name).Order().SequenceEqual(CodexConfig.DevelopmentTools.Order()))
                throw new InvalidDataException("development tools");
            async Task<Reply> Call(string name, Dictionary<string, object?> values, string expected = "OK")
            {
                var response = await client.CallToolAsync(name, values, cancellationToken: ct);
                if (response.Content.FirstOrDefault() is not TextContentBlock text ||
                    JsonSerializer.Deserialize<Reply>(text.Text, Data.Json) is not { } result)
                    throw new InvalidDataException("development response " + name);
                CheckPublicOutput(text.Text);
                if (result.Code != expected || result.Ok != (expected == "OK") || (response.IsError == true) == result.Ok)
                    throw new InvalidDataException($"{name} / {result.Code} / expected {expected}");
                if (name == "vm_test" && result.Ok &&
                    (response.Content.Last() is not ImageContentBlock { MimeType: "image/png" } png || png.DecodedData.Length < 24))
                    throw new InvalidDataException("vm_test PNG");
                return result;
            }
            await Call("vm_session", new());
            using (var guard = new LeaseGuard(db, vm))
            {
                var busy = await Call("vm_session", new());
                if (!((JsonElement)busy.Evidence!).GetProperty("busy").GetBoolean())
                    throw new InvalidDataException("busy session not reported");
                await Call("vm_prepare", new(), "BUSY");
                await Call("vm_power", new() { ["action"] = "stop" }, "BUSY");
            }
            await Call("vm_prepare", new());
            await Call("vm_power", new() { ["action"] = "observe" });
            await Call("vm_power", new() { ["action"] = "reset" }, "BAD_REQUEST");
            await Call("vm_power", new() { ["action"] = "run" }, "BAD_REQUEST");
            await Call("vm_power", new() { ["action"] = "start", ["vmId"] = db.All()[1].Id }, "NOT_ALLOWED");
            var ready = db.Get(vm.Id).State;
            db.UpdateState(vm.Id, ready with { Session = Link.Locked, Code = "SESSION_LOCKED" }, "모의 잠금");
            await Call("vm_power", new() { ["action"] = "observe" });
            await Call("vm_prepare", new(), "SESSION_LOCKED");
            db.UpdateState(vm.Id, ready with { Auth = Link.Failed, Code = "AUTH_FAILED" }, "모의 인증 실패");
            await Call("vm_power", new() { ["action"] = "observe" });
            await Call("vm_prepare", new(), "AUTH_FAILED");
            db.UpdateState(vm.Id, ready, "모의 정상 연결");
            foreach (var action in new[] { "suspend", "start", "stop" })
                await Call("vm_power", new() { ["action"] = action });
            await Call("vm_prepare", new());
            if (db.Get(vm.Id).State.Power != Power.Running) throw new InvalidDataException("automatic preparation");
            await Call("vm_run", new() { ["source"] = "" }, "BAD_REQUEST");
            await Call("vm_test", new() { ["source"] = source, ["vmId"] = "bad" }, "BAD_REQUEST");
            await Call("vm_run", new() { ["source"] = "..\\outside.exe" }, "INVALID_PATH");
            await Call("vm_run", new() { ["source"] = folder }, "INVALID_PATH");
            var pick = await Call("vm_run", new() { ["source"] = "test.zip" }, "SELECT_APP");
            if (((JsonElement)pick.Evidence!).GetProperty("applications").GetArrayLength() != 2)
                throw new InvalidDataException("application list");
            foreach (string name in new[] { "vm_run", "vm_test" })
            {
                var claim = await Call(name, name == "vm_run"
                    ? new() { ["source"] = "Single.exe" }
                    : new() { ["source"] = "test.zip", ["application"] = "Second.exe" });
                AssertClaim(claim, vm);
                var keys = new Dictionary<string, object?>
                    { ["vmId"] = vm.Id, ["runId"] = claim.RunId, ["leaseId"] = claim.LeaseId };
                await Call("vm_finish", new(keys) { ["runId"] = Guid.NewGuid().ToString("N") }, "NOT_ALLOWED");
                await Call("vm_inspect_ui", keys);
                var session = await Call("vm_session", new());
                if (JsonSerializer.Serialize(session, Data.Json).Contains(claim.LeaseId))
                    throw new InvalidDataException("exposed lease");
                await Call("vm_run", new() { ["source"] = "Single.exe" }, "BUSY");
                if (name == "vm_test")
                {
                    db.SetAccess(db.Get(vm.Id), Access.None);
                    await Call("vm_prepare", new(), "NOT_ALLOWED");
                    await Call("vm_power", new() { ["action"] = "start" }, "NOT_ALLOWED");
                    await Call("vm_run", new() { ["source"] = source }, "NOT_ALLOWED");
                }
                var done = await Call("vm_finish", keys);
                string expected = name == "vm_run" ? "OK" : "SKIPPED";
                if (((JsonElement)done.Evidence!).GetProperty("cleanup").GetString() != expected)
                    throw new InvalidDataException("finish cleanup status");
            }
            if (new History(db).Inspect(vm) != null || db.Get(vm.Id).Projects.Length != 0)
                throw new InvalidDataException("development lease or project remaining");
            Console.WriteLine("PASS development stdio / 19 tools / test PNG / scoped files / busy / revoke / finish");
        }
        finally
        {
            if (Path.GetFileName(temp) == "dk-vm-demo-" + id && Data.IsId(id) && Directory.Exists(temp) &&
                Path.GetDirectoryName(temp) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                Directory.Delete(LocalPath.Plain(temp), true);
        }
    }

    static void AssertClaim(Reply reply, Profile vm)
    {
        if (reply.VmId != vm.Id || !Data.IsId(reply.RunId) || !Data.IsId(reply.LeaseId))
            throw new InvalidDataException("development claim");
    }

    static void CheckPublicOutput(string json)
    {
        foreach (string value in new[] { "PRIVATE_VM_NAME", "dk-vm-demo-", ".vmx", "C:\\\\Demo", "D:\\\\Demo", "CredentialId", "GuestRoot" })
            if (json.Contains(value, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("private fixture field in response");
    }
}
