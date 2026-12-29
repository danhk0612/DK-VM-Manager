using DK.Vm;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

internal static class ProductProbe
{
    static async Task Deployment(Profile vm, string cli, string instance, CancellationToken ct, bool ui = false, string priorRun = "")
    {
        var transport = new StdioClientTransport(new()
        {
            Command = cli, Arguments = ["--mcp", "--demo", "--instance", instance], Name = "dk-vm-deployment",
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var names = (await client.ListToolsAsync(cancellationToken: ct)).Select(x => x.Name).Order();
        string[] expectedNames = ["vm_acquire","vm_collect_logs","vm_deploy","vm_launch","vm_list","vm_release","vm_renew","vm_status"];
        if (priorRun.Length > 0) expectedNames = ["vm_acquire","vm_collect_logs","vm_list","vm_release","vm_renew","vm_status"];
        if (ui) expectedNames = [.. expectedNames, "vm_click", "vm_inspect_ui", "vm_key", "vm_type"];
        if (!names.SequenceEqual(expectedNames.Order()))
            throw new Exception("deployment tools");
        string project = vm.Projects.Single().Name;
        async Task<Reply> Call(string name, Dictionary<string,object?> parameters, string expected = "OK")
        {
            var raw = await client.CallToolAsync(name, parameters, cancellationToken: ct);
            if (raw.Content.Single() is not TextContentBlock text ||
                JsonSerializer.Deserialize<Reply>(text.Text, Data.Json) is not { } value || value.Code != expected ||
                raw.IsError == true != (expected != "OK")) throw new InvalidDataException(name + " " + expected);
            return value;
        }
        if (priorRun.Length > 0)
        {
            var scope = new Dictionary<string, object?> { ["vmId"] = vm.Id, ["project"] = project, ["runId"] = Guid.NewGuid().ToString("N") };
            await Call("vm_acquire", scope, "NOT_ALLOWED");
            scope["runId"] = priorRun;
            var receipt = await Call("vm_acquire", scope);
            if (receipt.RunId != priorRun) throw new InvalidDataException("receipt run");
            await Call("vm_collect_logs", new() { ["vmId"] = vm.Id, ["leaseId"] = receipt.LeaseId, ["runId"] = priorRun });
            await Call("vm_release", new() { ["vmId"] = vm.Id, ["leaseId"] = receipt.LeaseId });
            Console.WriteLine("PASS product stdio / 6 tools / receipt only / prior project and run / unknown denied");
            return;
        }
        var own = await Call("vm_acquire", new() { ["vmId"] = vm.Id, ["project"] = project });
        Dictionary<string, object?> options = new() { ["vmId"] = vm.Id, ["leaseId"] = own.LeaseId, ["runId"] = own.RunId };
        options["appId"] = project;
        await Call("vm_launch", options, "INVALID_STAGE");
        options.Remove("appId");
        options["project"] = project;
        await Call("vm_deploy", options);
        options.Remove("project");
        options["appId"] = project;
        await Call("vm_launch", options);
        await Call("vm_launch", options, "INVALID_STAGE");
        options.Remove("appId");
        if (ui)
        {
            options["element"] = "SampleButton";
            await Call("vm_click", options, "TARGET_CHANGED");
            options.Remove("element");
            await Call("vm_inspect_ui", options);
            options["element"] = "SampleButton";
            await Call("vm_click", options);
            await Call("vm_click", options, "TARGET_CHANGED");
            options.Remove("element");
            await Call("vm_inspect_ui", options);
            options["element"] = "SampleEdit";
            options["text"] = "DO_NOT_RECORD";
            await Call("vm_type", options);
            options.Remove("text");
            options.Remove("element");
            await Call("vm_inspect_ui", options);
            options["element"] = "SampleEdit";
            options["key"] = "Enter";
            await Call("vm_key", options);
            options.Remove("key");
            options.Remove("element");
            await Call("vm_inspect_ui", options);
            options["element"] = "SampleEdit";
            options["key"] = "not-a-key";
            await Call("vm_key", options, "BAD_REQUEST");
            options.Remove("element");
            options.Remove("key");
        }
        await Call("vm_collect_logs", options);
        options.Remove("runId");
        await Call("vm_release", options);
        Console.WriteLine(ui ? "PASS product stdio / 12 tools / guarded UI actions / invalid target and key blocked" : "PASS product stdio / 8 tools / registered project / deploy / launch / duplicate blocked / collect");
    }

    public static async Task Test(string cli, CancellationToken ct)
    {
        string instance = Guid.NewGuid().ToString("N");
        string temp = Path.Combine(Path.GetTempPath(), "dk-vm-demo-" + instance);
        if (Directory.Exists(temp)) throw new IOException();
        try
        {
            var db = new Catalog(temp, true);
            db.Seed(2);
            var visible = db.All()[0];
            var hidden = db.All()[1];
            db.SetAccess(visible, Access.Read | Access.Capture);
            var transport = new StdioClientTransport(new()
            {
                Command = cli, Arguments = ["--mcp", "--demo", "--instance", instance], Name = "dk-vm-product",
                InheritEnvironmentVariables = false,
                EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
            });
            await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2025-11-25" },
                cancellationToken: ct);
            async Task<(Reply Value, CallToolResult Raw)> Call(string name, Dictionary<string,object?> parameters, bool fail = false)
            {
                var raw = await client.CallToolAsync(name, parameters, cancellationToken: ct);
                if ((raw.IsError == true) != fail || raw.Content.FirstOrDefault() is not TextContentBlock text ||
                    text.Text.Contains("vmx", StringComparison.OrdinalIgnoreCase) || text.Text.Contains(hidden.Name) ||
                    text.Text.Contains(hidden.Id) || text.Text.Contains("GuestRoot")) throw new InvalidDataException(name);
                var value = JsonSerializer.Deserialize<Reply>(text.Text, Data.Json)!;
                if (value.Ok == fail) throw new InvalidDataException(name);
                return (value, raw);
            }
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            if (!tools.Select(t => t.Name).Order().SequenceEqual(
                ["vm_acquire","vm_list","vm_release","vm_renew","vm_screenshot","vm_status"])) throw new Exception("tool list");
            var list = await Call("vm_list", new());
            if (((JsonElement)list.Value.Evidence!).GetArrayLength() != 1) throw new Exception("visible VM");
            await Call("vm_status", new() { ["vmId"] = visible.Id });
            var denied = await Call("vm_status", new() { ["vmId"] = hidden.Id }, true);
            if (denied.Value.Code != "NOT_ALLOWED") throw new Exception("denied");
            var lease = (await Call("vm_acquire", new() { ["vmId"] = visible.Id })).Value;
            Dictionary<string,object?> args = new() { ["vmId"] = visible.Id, ["leaseId"] = lease.LeaseId };
            await Call("vm_renew", args);
            args["runId"] = lease.RunId;
            var picture = await Call("vm_screenshot", args);
            if (picture.Raw.Content.Last() is not ImageContentBlock { MimeType: "image/png" } png || png.DecodedData.Length < 24)
                throw new Exception("image");
            db.SetAccess(db.Get(visible.Id), Access.Read);
            args.Remove("runId");
            if ((await Call("vm_renew", args, true)).Value.Code != "NOT_ALLOWED")
                throw new Exception("read-only renewal");
            args["runId"] = lease.RunId;
            db.SetAccess(db.Get(visible.Id), Access.None);
            await Call("vm_screenshot", args, true);
            args.Remove("runId");
            await Call("vm_release", args);
            if (((JsonElement)(await Call("vm_list", new())).Value.Evidence!).GetArrayLength() != 0)
                throw new Exception("permission change");
            Console.WriteLine("PASS product stdio / 6 tools / scoped list / status / denied / lease / PNG / read-only renewal denied / revoke / release");
            db.SetAccess(db.Get(visible.Id), Access.Read | Access.Deploy | Access.Launch | Access.Logs);
            await Deployment(visible, cli, instance, ct);
            db.SetAccess(db.Get(visible.Id), Access.Read | Access.Deploy | Access.Launch | Access.Logs | Access.Inspect | Access.Input);
            await Deployment(visible, cli, instance, ct, true);
            var previous = new History(db).Read(visible.Id).First(x => x.Action == "deploy" && x.Code == "OK");
            db.SetAccess(db.Get(visible.Id), Access.Read | Access.Logs);
            await Deployment(visible, cli, instance, ct, priorRun: previous.RunId);
            if (Directory.EnumerateFiles(temp, "*.json", SearchOption.AllDirectories).Any(file =>
                File.ReadAllText(file).Contains("DO_NOT_RECORD", StringComparison.Ordinal)))
                throw new InvalidDataException("typed value in local data");
        }
        finally
        {
            if (Path.GetFileName(temp) == "dk-vm-demo-" + instance && Data.IsId(instance) &&
                Path.GetDirectoryName(temp) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                Directory.Delete(temp, true);
        }
    }
}
