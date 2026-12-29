using System.Diagnostics;
using System.IO.Pipelines;
using System.Text.Json;
using DK.Vm;
using DK.Vm.Cli;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// Both endpoints are private to this process. The caller selects each field step explicitly.
internal static class DevelopmentFieldProbe
{
    const string Application = "DK-VM-Manager.exe";

    public static async Task<int> Verify(string id, string action)
    {
        string phase = "reservation";
        try
        {
            if (!Data.IsId(id) || action is not ("test" or "finish" or "finish-failed")) return 2;
            if (Process.GetProcessesByName("vmrun").Length != 0) throw new VmException("BUSY");
            var db = new Catalog(LocalPath.Below(Data.LegacyRoot, @"Output\dk-field-" + id), false);
            var dev = new Development(db);
            var p = db.All().Single();
            if (!Data.IsId(p.Id) || !p.FromCodex || !p.Encrypted || p.Projects.Length != 0 ||
                Environment.GetEnvironmentVariable("DKVM_TEST_VMX") is not { Length: > 0 } testVmx ||
                !LocalPath.Equal(p.Vmx, LocalPath.VmPath(testVmx)) || p.Ai != Development.All ||
                !dev.Available || dev.Default?.Id != p.Id ||
                dev.Settings is not { AutoStart: false, StopAfter: false })
                throw new VmException("CONFIG_MISMATCH");
            Legacy.Verify(p);
            using var outer = new LeaseGuard(Catalog.Open(false), p);
            if (outer.Current is not { Caller: Caller.Cli, Project: "", Stage: "requested", Active: false,
                    Uncertain: false, QuickProject: null, StopAfter: false } held ||
                held.RunId != id || held.VmId != p.Id || held.Expires <= DateTimeOffset.UtcNow)
                throw new VmException("NOT_ALLOWED");
            var history = new History(db);
            var manager = LocalPath.Below(dev.Inbox, "Manager");
            if (action == "test" && (history.Inspect(p) != null || !File.Exists(LocalPath.Below(manager, Application))))
                throw new VmException("INVALID_STAGE");
            // A normal finish can revisit previously busy folders. This probe is scoped to one run.
            if (history.Read(p.Id).Where(x => x.Action == "cleanup").DistinctBy(x => x.RunId)
                .Any(x => x.Code == "GUEST_BUSY")) throw new VmException("REVIEW_REQUIRED");

            Lease ActiveTest(bool failed = false)
            {
                if (history.Inspect(p) is not { Caller: Caller.Mcp, Stage: "requested", Active: false,
                        Uncertain: false, StopAfter: false,
                        QuickProject: { Application: Application }, QuickSource: not null } current ||
                    (!failed && (current.Failed || current.VerificationPending)) ||
                    (failed && !current.Failed && !current.VerificationPending) ||
                    current.VmId != p.Id || !Data.IsId(current.Id) || !Data.IsId(current.RunId) ||
                    current.Expires <= DateTimeOffset.UtcNow || !LocalPath.Equal(current.QuickSource, manager) ||
                    !LocalPath.Equal(current.QuickProject.Folder, manager)) throw new VmException("INVALID_STAGE");
                return current;
            }

            var requests = new Pipe();
            var responses = new Pipe();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var remaining = held.Expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new VmException("LEASE_EXPIRED");
            if (remaining < TimeSpan.FromMinutes(5)) timeout.CancelAfter(remaining);
            var ct = timeout.Token;
            phase = "connect";
            var server = Protocol.Serve(db, ct, new StreamServerTransport(
                requests.Reader.AsStream(), responses.Writer.AsStream(), "development-field", null));
            try
            {
                var transport = new StreamClientTransport(requests.Writer.AsStream(), responses.Reader.AsStream(), null);
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                if (client.ServerInfo is not { Name: "dk_vm_manager", Version: "0.2.0" } ||
                    tools.Count != 19 || !tools.Select(t => t.Name).Order().SequenceEqual(CodexConfig.DevelopmentTools.Order()))
                    throw new VmException("MCP_TOOLS");
                async Task<(Reply Reply, CallToolResult Raw)> Call(string name, Dictionary<string, object?> args)
                {
                    phase = name;
                    ct.ThrowIfCancellationRequested();
                    var latest = db.All().Single();
                    if (!p.SameTarget(latest) || latest.Development != p.Development || latest.Ai != Development.All)
                        throw new VmException("STALE");
                    var raw = await client.CallToolAsync(name, args, cancellationToken: ct);
                    if (raw.Content.FirstOrDefault() is not TextContentBlock text ||
                        JsonSerializer.Deserialize<Reply>(text.Text, Data.Json) is not { } result)
                        throw new VmException("MCP_CALL");
                    if (!result.Ok) throw new VmException(result.Code);
                    if (raw.IsError == true || result.Code != "OK" || result.HistoryWarning || result.VmId != p.Id)
                        throw new VmException("INVALID_DATA");
                    return (result, raw);
                }
                static JsonElement Evidence(Reply reply) => (JsonElement)reply.Evidence!;
                if (action == "test")
                {
                    if (Evidence((await Call("vm_session", new())).Reply).GetProperty("busy").GetBoolean())
                        throw new VmException("BUSY");
                    var observed = (await Call("vm_power", new() { ["action"] = "observe" })).Reply;
                    if (Evidence(observed).Deserialize<VmState>(Data.Json) is not { Power: Power.Running, Tools: Link.Ready })
                        throw new VmException("TOOLS_NOT_READY");
                    var ready = (await Call("vm_prepare", new())).Reply;
                    if (Evidence(ready).Deserialize<VmState>(Data.Json) is not
                        { Power: Power.Running, Tools: Link.Ready, Auth: Link.Ready, Session: Link.Ready })
                        throw new VmException("SESSION_UNKNOWN");
                    var (claim, raw) = await Call("vm_test", new() { ["source"] = "Manager", ["application"] = Application });
                    var evidence = Evidence(claim);
                    var lease = ActiveTest();
                    if (claim.LeaseId != lease.Id || claim.RunId != lease.RunId ||
                        evidence.GetProperty("mock").GetBoolean() || evidence.GetProperty("receipt").GetString() != "OK" ||
                        !evidence.GetProperty("window").GetProperty("windowConfirmed").GetBoolean() ||
                        evidence.GetProperty("capture").GetString() != "OK") throw new VmException("INVALID_RECEIPT");
                    var records = history.Read(p.Id).Where(x => x.RunId == claim.RunId && x.Code == "OK").ToArray();
                    if (!new[] { "deploy", "launch", "collect", "verify", "screenshot", "test" }
                        .All(step => records.Any(x => x.Action == step))) throw new VmException("INVALID_DATA");
                    var file = history.Image(records.Single(x => x.Action == "screenshot"));
                    if (file == null || raw.Content.Last() is not ImageContentBlock { MimeType: "image/png" } png ||
                        png.DecodedData.Length < 1024 || !File.ReadAllBytes(file).AsSpan().SequenceEqual(png.DecodedData.Span))
                        throw new VmException("INVALID_IMAGE");
                    var renew = (await Call("vm_renew", new() { ["vmId"] = p.Id, ["leaseId"] = lease.Id })).Reply;
                    var renewed = ActiveTest();
                    if (renew.LeaseId != lease.Id || renew.RunId != lease.RunId || renewed.Id != lease.Id ||
                        renewed.Expires <= lease.Expires) throw new VmException("LEASE_EXPIRED");
                }
                else
                {
                    bool failed = action == "finish-failed";
                    var lease = ActiveTest(failed);
                    if (!history.Read(p.Id).Any(x => x.RunId == lease.RunId && x.Action == "test" && (x.Code != "OK") == failed))
                        throw new VmException("INVALID_STAGE");
                    var end = (await Call("vm_finish", new()
                        { ["vmId"] = p.Id, ["runId"] = lease.RunId, ["leaseId"] = lease.Id })).Reply;
                    var evidence = Evidence(end);
                    if (end.RunId != lease.RunId || evidence.GetProperty("mock").GetBoolean() ||
                        !evidence.GetProperty("released").GetBoolean() ||
                        evidence.GetProperty("cleanup").GetString() != (failed ? "SKIPPED" : "OK") ||
                        evidence.GetProperty("deferred").GetString() != "SKIPPED" ||
                        evidence.GetProperty("shutdown").GetString() != "SKIPPED" || history.Inspect(p) != null)
                        throw new VmException("REVIEW_REQUIRED");
                }
            }
            finally
            {
                await timeout.CancelAsync();
                try { await server; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            Console.WriteLine(action == "test"
                ? "PASS field SDK / 19 tools / ready / receipt / window / PNG / renewed and held"
                : action == "finish-failed" ? "PASS field SDK / failed run preserved / released / power unchanged"
                : "PASS field SDK / cleanup / released / power unchanged");
            return 0;
        }
        catch (Exception ex)
        {
            string code = Messages.Code(ex);
            if (code.Length > 40 || code.Any(c => !char.IsAsciiLetterUpper(c) && c != '_')) code = "FAILED";
            Console.WriteLine($"FAIL field SDK / {phase} / {code}");
            return 1;
        }
    }
}
