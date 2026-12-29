using System.Diagnostics;
using System.Text.Json;
using DK.Vm;
using DK.Vm.Cli;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// Test-only process boundary. It links the same CLI and stdio handlers as dkvm.exe, using an
// isolated catalog while the designated field test owns the VM. Never loaded by the product.
internal static class FieldProbe
{
    static string RequireTestVm(Profile vm)
    {
        if (!vm.FromCodex || !vm.Encrypted ||
            Environment.GetEnvironmentVariable("DKVM_TEST_VMX") is not { Length: > 0 } testVmx ||
            !LocalPath.Equal(vm.Vmx, LocalPath.VmPath(testVmx)))
            throw new VmException("CONFIG_MISMATCH");
        return testVmx;
    }

    static Catalog Isolated(string id)
    {
        if (!Data.IsId(id)) throw new VmException("INVALID_PATH");
        var root = LocalPath.Below(Data.LegacyRoot, @"Output\dk-field-" + id);
        var field = new Catalog(root, false).All().Single();
        Legacy.Verify(field);
        RequireTestVm(field);
        using var guard = new LeaseGuard(Catalog.Open(false), field);
        if (guard.Current is not { Project: "DK-VM-Manager", Caller: Caller.Cli, Stage: "requested",
                Active: false, Uncertain: false } lease || lease.RunId != id || lease.VmId != field.Id ||
            lease.Expires <= DateTimeOffset.UtcNow) throw new VmException("BUSY");
        return new Catalog(LocalPath.Below(root, "local-probe"), false);
    }

    public static async Task<int> Child(string id, string[] args)
    {
        try
        {
            if (args.Length == 0 || args.Contains("--demo") ||
                args[0] is not ("--mcp" or "list" or "status" or "acquire" or "release" or "screenshot")) return 2;
            var db = Isolated(id);
            var only = db.All().Single();
            RequireTestVm(only);
            if (only.Ai != (Access.Read | Access.Capture) || only.Projects.Length != 0) return 3;
            Legacy.Verify(only);
            return await CommandLine.Run(args, _ => db);
        }
        catch { return 1; }
    }

    public static async Task<int> Verify(string id)
    {
        Catalog? db = null;
        bool changed = false;
        using var expiry = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = expiry.Token;
        try
        {
            if (!VMwareBackend.Enabled("screenshot")) throw new VmException("UNSUPPORTED");
            db = Isolated(id);
            if (Directory.Exists(db.Root)) throw new VmException("CONFLICT");
            var vm = Legacy.Load() with { Name = "DK field test" };
            string testVmx = RequireTestVm(vm);
            db.Save(vm, true);
            var check = await new Operations(db).Invoke(new("check", vm.Id), Caller.Desktop, ct);
            if (!check.Ok) throw new VmException(check.Code);
            db.SetAccess(db.Get(vm.Id), Access.Read | Access.Capture);
            changed = true;
            async Task<Reply> Cli(params string[] args)
            {
                var launch = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                    CreateNoWindow = true, ArgumentList = { "--field-child", id }
                };
                foreach (var word in args) launch.ArgumentList.Add(word);
                launch.ArgumentList.Add("--json");
                using var process = Process.Start(launch)!;
                var stdout = process.StandardOutput.ReadToEndAsync(ct);
                var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                await process.WaitForExitAsync(ct);
                await stderr;
                var result = JsonSerializer.Deserialize<Reply>(await stdout, Data.Json)!;
                if (!result.Ok || process.ExitCode != 0) throw new VmException(result.Code);
                return result;
            }
            static JsonElement DataOf(Reply value) => (JsonElement)value.Evidence!;
            if (DataOf(await Cli("list")).GetArrayLength() != 1 ||
                DataOf(await Cli("status", "--vm", vm.Id)).GetProperty("state").GetProperty("code").GetString() != "OK")
                throw new VmException("INVALID_DATA");
            var variables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
            variables["DKVM_TEST_VMX"] = testVmx;
            var sdk = new StdioClientTransport(new()
            {
                Command = Environment.ProcessPath!, Arguments = ["--field-child", id, "--mcp"],
                Name = "local-only", InheritEnvironmentVariables = false,
                EnvironmentVariables = variables
            });
            await using var client = await McpClient.CreateAsync(sdk, cancellationToken: ct);
            var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).Order().ToArray();
            if (!tools.SequenceEqual(["vm_acquire","vm_list","vm_release","vm_renew","vm_screenshot","vm_status"]))
                throw new VmException("MCP_TOOLS");
            async Task<(Reply, CallToolResult)> Call(string name, Dictionary<string,object?> args, string expected = "OK")
            {
                var raw = await client.CallToolAsync(name, args, cancellationToken: ct);
                var reply = JsonSerializer.Deserialize<Reply>(((TextContentBlock)raw.Content.First()).Text, Data.Json)!;
                if (reply.Code != expected || reply.Ok == (raw.IsError == true)) throw new VmException("MCP_CALL");
                return (reply, raw);
            }
            Dictionary<string,object?> target = new() { ["vmId"] = vm.Id };
            if (DataOf((await Call("vm_list", new())).Item1).GetArrayLength() != 1) throw new VmException("INVALID_DATA");
            await Call("vm_status", target);
            var first = await Cli("acquire", "--vm", vm.Id);
            try
            {
                await Call("vm_acquire", target, "BUSY");
                var image = await Cli("screenshot", "--vm", vm.Id, "--lease", first.LeaseId, "--run", first.RunId);
                if (DataOf(image).GetProperty("mock").GetBoolean() || DataOf(image).GetProperty("bytes").GetInt32() < 1024)
                    throw new VmException("INVALID_IMAGE");
            }
            finally { await Cli("release", "--vm", vm.Id, "--lease", first.LeaseId); }
            Console.WriteLine("PASS field CLI / list status acquire screenshot release / MCP BUSY");
            var claim = (await Call("vm_acquire", target)).Item1;
            target["leaseId"] = claim.LeaseId;
            try
            {
                await Call("vm_renew", target);
                target["runId"] = claim.RunId;
                var (metadata, capture) = await Call("vm_screenshot", target);
                if (capture.Content.Last() is not ImageContentBlock { MimeType: "image/png" } png ||
                    DataOf(metadata).GetProperty("mock").GetBoolean()) throw new VmException("INVALID_IMAGE");
                var history = new History(db);
                var path = history.Image(history.Read(vm.Id).Single(x => x.Action == "screenshot" && x.RunId == claim.RunId));
                if (path == null || !File.ReadAllBytes(path).AsSpan().SequenceEqual(png.DecodedData.Span))
                    throw new VmException("INVALID_IMAGE");
                Console.WriteLine("PASS field SDK / 6 tools / PNG equals captured file");
            }
            finally { target.Remove("runId"); await Call("vm_release", target); }
            return 0;
        }
        catch (Exception ex) { Console.WriteLine("FAIL field / " + Messages.Code(ex)); return 1; }
        finally
        {
            if (changed)
            {
                db!.SetAccess(db.All().Single(), Access.None);
                if (db.All().Single().Ai != Access.None) throw new VmException("STALE");
                Console.WriteLine("PASS local test permission revoked");
            }
        }
    }
}
