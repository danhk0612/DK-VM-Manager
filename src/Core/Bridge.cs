using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DK.Vm;

public sealed record BridgeResult(string Code, string Info = "", string? LocalFile = null);

// An ordinary cancellation after submission cannot prove that the guest received nothing.
internal sealed class BeforeDispatchCanceled(CancellationToken token) : OperationCanceledException(token);

public static class Bridge
{
    static readonly Lazy<string> Script = new(() => Convert.ToBase64String(Encoding.Unicode.GetBytes(Pack("Bridge.ps1"))));
    static readonly Lazy<string> Guest = new(() => Pack("Guest.ps1"));
    static readonly Lazy<string> GuestCleanup = new(() => Pack("GuestCleanup.ps1"));
    static readonly Lazy<string> GuestUi = new(() => Pack("GuestUi.ps1"));

    static string Pack(string name)
    {
        // Only fixed, embedded scripts are compressed. Job fields remain separate JSON data.
        using var resource = typeof(Bridge).Assembly.GetManifestResourceStream(name)!;
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.SmallestSize, true)) resource.CopyTo(zip);
        return """
            $ErrorActionPreference='Stop'
            $packed=[IO.MemoryStream]::new([Convert]::FromBase64String('
            """ + Convert.ToBase64String(buffer.ToArray()) + """
            '))
            $stream=[IO.Compression.GZipStream]::new($packed,[IO.Compression.CompressionMode]::Decompress)
            $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8,$true)
            try { $fixed=[scriptblock]::Create($reader.ReadToEnd()) } finally { $reader.Dispose() }
            & $fixed
            exit $LASTEXITCODE
            """;
    }

    public static async Task<VmState> Check(Profile p, bool mock, CancellationToken ct, bool toolsOnly = false)
    {
        if (mock)
        {
            await Task.Delay(140, ct);
            if (p.State.Power == Power.Stopped) return ToState("STOPPED") with { Os = p.State.Os };
            if (p.State.Power == Power.Suspended) return ToState("SUSPENDED") with { Os = p.State.Os };
            // A tools-only observation can refresh Code without clearing the guest state.
            if (p.State.Auth == Link.Failed) return p.State with { Checked = DateTimeOffset.Now, Code = "AUTH_FAILED" };
            if (p.State.Session == Link.Locked) return p.State with { Checked = DateTimeOffset.Now, Code = "SESSION_LOCKED" };
            if (p.State.Auth == Link.Ready && p.State.Session == Link.Unknown)
                return p.State with { Checked = DateTimeOffset.Now, Code = "SESSION_UNKNOWN" };
            return p.State.Code is "AUTH_FAILED" or "SESSION_LOCKED" or "SESSION_UNKNOWN" or "STOPPED" or "SUSPENDED" or "TOOLS_NOT_READY"
                ? p.State with { Checked = DateTimeOffset.Now }
                : new(Power.Running, Link.Ready, Link.Ready, Link.Ready, DateTimeOffset.Now, "OK", "Windows 11 (모의)");
        }
        var result = await Call(p, toolsOnly ? "tools" : "check", null, ct);
        return ToState(result.Code);
    }

    public static VmState ToState(string code)
    {
        var now = DateTimeOffset.Now;
        return code switch
        {
            "OK" => new(Power.Running, Link.Ready, Link.Ready, Link.Ready, now, code),
            "TOOLS_READY" => new(Power.Running, Link.Ready, Checked: now, Code: code),
            "AUTH_FAILED" => new(Power.Running, Link.Ready, Link.Failed, Checked: now, Code: code),
            "SESSION_UNKNOWN" => new(Power.Running, Link.Ready, Link.Ready, Link.Unknown, now, code),
            "SESSION_LOCKED" => new(Power.Running, Link.Ready, Link.Ready, Link.Locked, now, code),
            "STOPPED" => new(Power.Stopped, Checked: now, Code: code),
            "SUSPENDED" => new(Power.Suspended, Checked: now, Code: code),
            "TOOLS_NOT_READY" => new(Power.Unknown, Link.Failed, Checked: now, Code: code),
            _ => new(Checked: now, Code: code)
        };
    }

    internal static bool OtherVmrun()
    {
        var running = Process.GetProcessesByName("vmrun");
        foreach (var p in running) p.Dispose();
        return running.Length != 0;
    }

    // Only the local registration UI needs unregistered paths. Never return these to CLI or MCP.
    public static async Task<string[]> Running(CancellationToken ct)
    {
        var result = await Transmit(null, "inventory", null, ct);
        if (result.Code != "OK") throw new VmException(result.Code);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in result.Info.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var path = LocalPath.VmPath(entry);
                if (Path.GetExtension(path).Equals(".vmx", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                    paths.Add(path);
            }
            catch (Exception ex) when (ex is VmException or IOException or UnauthorizedAccessException) { }
        }
        return paths.ToArray();
    }

    internal static Task<BridgeResult> Call(Profile p, string operation, object? data, CancellationToken ct)
        => Transmit(p, operation, data, ct);

    static async Task<BridgeResult> Transmit(Profile? p, string operation, object? data, CancellationToken ct)
    {
        if (OtherVmrun()) return new("BUSY");
        if (!File.Exists(LocalPath.Plain(Data.Tool))) return new("TOOL_MISSING");
        if (p != null)
        {
            if (p.FromCodex) Legacy.Verify(p);
            if (!File.Exists(LocalPath.Plain(p.Vmx)) || !p.Vmx.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase))
                return new("VMX_MISSING");
            if (!p.FromCodex && operation is "power" or "cleanup") return new("UNSUPPORTED");
            if (!p.FromCodex && (p.Encrypted || operation is not ("tools" or "observe" or "snapshots")) && Data.IsId(p.CredentialId))
                LocalPath.Below(Data.AppRoot, $@"Credentials\{p.CredentialId}.json");
        }
        else if (operation != "inventory") return new("NOT_ALLOWED");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Script.Value }
        };
        // Windows PowerShell 5.1 must resolve its own signed built-in modules even under pwsh 7.
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        using var process = new Process { StartInfo = start };
        if (ct.IsCancellationRequested) throw new BeforeDispatchCanceled(ct);
        if (!process.Start()) throw new VmException("BRIDGE_FAILED");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(operation switch
        {
            "check" or "tools" or "inventory" or "observe" => 30,
            "deploy" or "cleanup" => 150,
            _ => 120
        }));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            string body = JsonSerializer.Serialize(new { profile = p == null ? null : new { p.Vmx, p.FromCodex, p.Encrypted,
                p.GuestRoot, p.CredentialId }, operation, data, guest = operation switch
                {
                    "ui" => GuestUi.Value,
                    "cleanup" => GuestCleanup.Value,
                    "deploy" or "launch" or "collect" => Guest.Value,
                    _ => ""
                } }, Data.Json);
            await process.StandardInput.WriteAsync(body.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            await stderr;
            if (process.ExitCode != 0) return new("BRIDGE_FAILED");
            return JsonSerializer.Deserialize<BridgeResult>(await stdout, Data.Json) ?? new("BRIDGE_FAILED");
        }
        catch (OperationCanceledException)
        {
            // Starting a VM can create a long-lived process. Never terminate it on cancellation.
            if (!process.HasExited) process.Kill(entireProcessTree: operation != "power");
            if (operation == "power") return new("POWER_UNCERTAIN");
            ct.ThrowIfCancellationRequested();
            throw new VmException("TIMEOUT");
        }
        catch (JsonException) { return new("BRIDGE_FAILED"); }
    }
}
