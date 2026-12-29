using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DK.Vm;

public sealed class VMwareBackend : IBackend
{
    // Power and cleanup additionally require the existing CodexVM registration.
    public static bool Enabled(string action) => action is
        "start" or "stop" or "suspend" or "cleanup" or "snapshots" or "deploy" or "launch" or
        "collect" or "screenshot" or "verify" or "inspect" or "type" or "key" or "click";
    public Task<VmState> Inspect(Profile p, bool toolsOnly, CancellationToken ct) => Bridge.Check(p, false, ct, toolsOnly);

    public async Task<BridgeResult> Run(string action, Profile p, Lease lease, Project? project, string folder, CancellationToken ct)
    {
        if (action == "snapshots") return await Bridge.Call(p, "snapshots", null, ct);
        if (!Data.IsId(lease.RunId) || LocalPath.Check(p.GuestRoot).Length < 4) throw new VmException("INVALID_PATH");
        string run = Path.Combine(p.GuestRoot, "Apps", "dk-" + lease.RunId);
        if (action == "screenshot")
        {
            var path = LocalPath.Below(folder, Guid.NewGuid().ToString("N") + ".png");
            var image = await Bridge.Call(p, action, new { path }, ct);
            return image.Code == "OK" ? new("OK", Path.GetFileName(path)) : image;
        }
        if (action == "deploy" && project != null)
        {
            Package zip;
            try { zip = await Packages.Build(project, folder, ct); }
            catch (OperationCanceledException) { throw new VmException("PACK_CANCELLED"); }
            // The archive is transport-only. Keep the original build folder and the receipt.
            try
            {
                var path = LocalPath.Below(folder, Guid.NewGuid().ToString("N") + ".json");
                var response = await Bridge.Call(p, action, new { run, path, zip.File, zip.Count, zip.Sha256 }, ct);
                return response.Code == "OK" ? response with { LocalFile = path } : response;
            }
            finally { File.Delete(LocalPath.Plain(zip.File)); }
        }
        if (action == "launch" && project != null)
        {
            LocalPath.Below(project.Folder, project.Application);
            return await Bridge.Call(p, action, new { run, app = project.Application.Replace('/', '\\') }, ct);
        }
        if (action == "collect")
        {
            var path = LocalPath.Below(folder, Guid.NewGuid().ToString("N") + ".json");
            var result = await Bridge.Call(p, action, new { run, path }, ct);
            return result with { LocalFile = path };
        }
        if (action == "cleanup")
        {
            if (!p.FromCodex || p.Id != lease.VmId || lease.Stage is not ("deployed" or "requested" or "cleanup"))
                return new("UNSUPPORTED");
            Transfer? evidence;
            try { evidence = ReadTransfer(folder, lease.RunId, ct); }
            catch (JsonException) { return new("GUEST_CHANGED"); }
            if (evidence == null) return new("GUEST_CHANGED");
            return await Bridge.Call(p, action, new { run, evidence.Sha256, evidence.Count, evidence.Reports, evidence.Receipt }, ct);
        }
        return new("UNSUPPORTED");
    }

    sealed record Transfer(string Sha256, int Count, string Reports, string Receipt);

    // A guest receipt alone cannot establish ownership. Require our own verified upload
    // receipt and bind every guest-side UI report to the copy received by this run.
    static Transfer? ReadTransfer(string folder, string runId, CancellationToken ct)
    {
        var reports = new List<string>();
        string? hash = null;
        int count = 0;
        string? deployment = null, launch = null;
        foreach (string file in Directory.EnumerateFiles(LocalPath.Plain(folder), "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            string id = Path.GetFileNameWithoutExtension(file);
            if (!Data.IsId(id)) continue;
            if (new FileInfo(LocalPath.Plain(file)).Length > 65536) return null;
            byte[] bytes = File.ReadAllBytes(file);
            var json = JsonSerializer.Deserialize<JsonElement>(
                bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes.AsSpan());
            if (json.ValueKind != JsonValueKind.Object) return null;
            if (json.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                reports.Add(id + Convert.ToHexString(SHA256.HashData(bytes)));
                continue;
            }
            if (!json.TryGetProperty("runId", out var source) || source.ValueKind != JsonValueKind.String || !source.ValueEquals(runId) ||
                !json.TryGetProperty("stage", out var stage) || stage.ValueKind != JsonValueKind.String) return null;
            string fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            if (stage.GetString() == "requested")
            {
                if (launch != null && fingerprint != launch) return null;
                launch = fingerprint;
                continue;
            }
            if (stage.GetString() != "deployed" || !json.TryGetProperty("sha256", out var digest) ||
                digest.ValueKind != JsonValueKind.String || !json.TryGetProperty("count", out var size) ||
                size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out int n)) return null;
            if (deployment != null && fingerprint != deployment) return null;
            hash = digest.GetString();
            count = n;
            deployment = fingerprint;
        }
        if (hash?.Length != 64 || count is <= 0 or > 10000 || deployment == null) return null;
        reports.Sort(StringComparer.Ordinal);
        return new(hash, count, Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(reports)))), launch ?? deployment);
    }
}
