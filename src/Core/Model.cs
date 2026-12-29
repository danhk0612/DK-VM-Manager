using System.Text.Json;
using System.Text.Json.Serialization;

namespace DK.Vm;

public enum Power { Unknown, Running, Stopped, Suspended }
public enum Link { Unknown, Ready, Failed, Locked, Missing }

public sealed record VmState(Power Power = Power.Unknown, Link Tools = Link.Unknown,
    Link Auth = Link.Unknown, Link Session = Link.Unknown, DateTimeOffset? Checked = null,
    string Code = "NOT_CHECKED", string Os = "미확인")
{
    [JsonIgnore] public bool StartedHere { get; init; }
    [JsonIgnore] internal bool ToolsInstalled { get; init; }
}

[Flags]
public enum Access
{
    None = 0, Read = 1, Capture = 2, Logs = 4, Deploy = 8, Launch = 16, Inspect = 32, Input = 64
}

public sealed record Project(string Name, string Folder, string Application = "", bool Default = false);

public sealed record Profile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public required string Vmx { get; init; }
    public string Group { get; init; } = "";
    public bool Favorite { get; init; }
    public bool FromCodex { get; init; }
    public bool Encrypted { get; init; }
    public string GuestRoot { get; init; } = "";
    public string CredentialId { get; init; } = "";
    public Project[] Projects { get; init; } = [];
    public Access Ai { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DevSettings? Development { get; init; }
    public VmState State { get; init; } = new();
    public string Recent { get; init; } = "";
    public string CurrentProject { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public bool SameTarget(Profile other) => Id == other.Id && LocalPath.Equal(Vmx, other.Vmx) &&
        FromCodex == other.FromCodex && CredentialId == other.CredentialId && Encrypted == other.Encrypted &&
        GuestRoot == other.GuestRoot && Projects.SequenceEqual(other.Projects);
}

public sealed record HistoryEntry(DateTimeOffset Time, string VmId, string Project, string Action,
    string Code, long DurationMs, string RunId, string Detail = "", string ImageName = "", string VmName = "");

public sealed class VmException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class Data
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };
    public static string AppRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DK-VM-Manager");
    public static string LegacyRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexVM");
    public static string Tool => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VMware", "VMware Workstation", "vmrun.exe");
    public static bool IsId(string? value) => Guid.TryParseExact(value, "N", out _);
}
