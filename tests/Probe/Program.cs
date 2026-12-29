using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

if (args is ["--field-development", ..])
{
    Environment.ExitCode = args is [_, var id, "test" or "finish" or "finish-failed"]
        ? await DevelopmentFieldProbe.Verify(id, args[2]) : 2;
    return;
}
if (args is ["--field-local", var fieldId])
{
    Environment.ExitCode = await FieldProbe.Verify(fieldId);
    return;
}
if (args is ["--field-child", var runId, .. var command])
{
    Environment.ExitCode = await FieldProbe.Child(runId, command);
    return;
}
const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
if (args is ["--cli", string path])
{
    await ProductProbe.Test(Path.GetFullPath(path), limit.Token);
    using var development = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await DevelopmentProbe.Test(Path.GetFullPath(path), development.Token);
    return;
}
if (args is ["server"])
{
    var options = new McpServerOptions
    {
        ServerInfo = new() { Name = "dk-vm-probe", Version = "0.2.0" },
        ToolCollection =
        [
            McpServerTool.Create(() => "fixture", new() { Name = "vm_list" }),
            McpServerTool.Create((string vmId) => vmId == "fixture" ? "running" : "NOT_ALLOWED",
                new() { Name = "vm_status" }),
            McpServerTool.Create(() => new CallToolResult {
                Content = [ImageContentBlock.FromBytes(Convert.FromBase64String(Pixel), "image/png")]
            }, new() { Name = "vm_screenshot" })
        ]
    };
    await using var server = McpServer.Create(new StdioServerTransport(options), options);
    await server.RunAsync(limit.Token);
    return;
}
foreach (string? version in new string?[] { "2025-11-25", null })
{
    var transport = new StdioClientTransport(new()
    {
        Command = Environment.ProcessPath!, Arguments = ["server"], Name = "local-probe",
        InheritEnvironmentVariables = false,
        EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
    });
    var ct = limit.Token;
    await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = version }, cancellationToken: ct);
    var tools = await client.ListToolsAsync(cancellationToken: ct);
    var list = await client.CallToolAsync("vm_list", cancellationToken: ct);
    var state = await client.CallToolAsync("vm_status", new Dictionary<string, object?> { ["vmId"] = "fixture" }, cancellationToken: ct);
    var image = await client.CallToolAsync("vm_screenshot", cancellationToken: ct);
    if (!tools.Select(t => t.Name).Order().SequenceEqual(["vm_list", "vm_screenshot", "vm_status"]) || list.Content.Single() is not TextContentBlock { Text: "fixture" } ||
        state.Content.Single() is not TextContentBlock { Text: "running" } ||
        image.Content.Single() is not ImageContentBlock { MimeType: "image/png" } block ||
        !block.DecodedData.Span.SequenceEqual(Convert.FromBase64String(Pixel)))
        throw new InvalidDataException("stdio 응답 불일치");
    Console.WriteLine($"PASS {version ?? "default"} / 3 tools / fixture / running / PNG");
}
