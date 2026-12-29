using System.Text.Json;

namespace DK.Vm;

public sealed record UiItem(string ControlType, string AutomationId, bool Enabled = false, bool Focused = false);
public sealed record UiEvidence(int Width, int Height, int Dpi, UiItem[] Items, bool Mock);
public sealed record UiFrame(int Width, int Height, int Dpi, string Hwnd, UiItem[] Items);
public sealed record UiCommand(string Element = "", string Text = "", string Key = "");

public static class GuestWindow
{
    public static bool IsUiAction(string action) => action is "verify" or "inspect" or "click" or "type" or "key";

    public static bool BlockedBeforeInput(Exception error) =>
        error is BeforeDispatchCanceled || error is VmException vm && BlockedBeforeInput(vm.Code);

    // A transport failure can occur after individual characters were accepted.
    // Only failures known to precede the first invocation permit ordinary release.
    public static bool BlockedBeforeInput(string code) => code is
        "BUSY" or "TOOL_MISSING" or "TOOL_UNTRUSTED" or "VMX_MISSING" or "CONFIG_MISSING" or
        "CONFIG_MISMATCH" or "VM_CHECK_FAILED" or "TOOLS_NOT_READY" or "AUTH_REQUIRED" or
        "AUTH_FAILED" or "SESSION_UNKNOWN" or "SESSION_LOCKED" or "TARGET_CHANGED" or "LIMIT";

    static string Cache(string folder) => LocalPath.Below(folder, "ui-frame.json");

    public static async Task<Reply> Run(Catalog db, Profile p, Project project, Lease lease, string folder,
        Request r, CancellationToken ct)
    {
        // The client supplies an element identifier, never a host/guest path, PID or window handle.
        if (!IsUiAction(r.Action) || lease.Stage != "requested" || project.Application == "" ||
            !Data.IsId(lease.RunId) || !db.Mock && !p.FromCodex)
            throw new VmException("UNSUPPORTED");
        var command = r.Ui ?? new UiCommand();
        if (r.Action == "verify")
        {
            if (!db.Mock)
            {
                LocalPath.Below(project.Folder, project.Application);
                var job = new { run = Path.Combine(LocalPath.Check(p.GuestRoot), "Apps", "dk-" + lease.RunId),
                    app = project.Application.Replace('/', '\\'), action = "verify" };
                var verified = await Bridge.Call(p, "ui", new { job }, ct);
                if (verified.Code != "OK") throw new VmException(verified.Code);
            }
            return new(true, "OK", p.Id, lease.RunId, Evidence: new { windowConfirmed = true, inputVerified = false });
        }
        var query = Guid.NewGuid().ToString("N");
        string resultFile = LocalPath.Below(folder, query + ".json");
        var last = r.Action == "inspect" ? null : Disk.Read<UiFrame?>(Cache(folder), null);
        if (r.Action != "inspect")
        {
            string required = r.Action == "click" ? "ControlType.Button" : "ControlType.Edit";
            if (last == null || command.Element.Length is 0 or > 128 || command.Element.Any(char.IsControl) ||
                last.Items.Count(x => x.AutomationId == command.Element) != 1 ||
                !last.Items.Any(x => x.AutomationId == command.Element && x.ControlType == required && x.Enabled &&
                    (r.Action == "click" || x.Focused)))
                throw new VmException("TARGET_CHANGED");
            if (r.Action == "type" && (command.Text.Length is 0 or > 128 ||
                System.Text.RegularExpressions.Regex.IsMatch(command.Text, @"[\p{C}\p{Zl}\p{Zp}]")) ||
                r.Action == "key" && command.Key is not ("Enter" or "Escape"))
                throw new VmException("BAD_REQUEST");
        }
        // Invalidate the old observation before refreshing or making any change. A failed
        // refresh must not authorize an action from an older view of the same window.
        if (File.Exists(Cache(folder)))
        {
            Disk.Write(Cache(folder), new UiFrame(0, 0, 0, "", []));
            new History(db).Track(p, lease.RunId, Cache(folder));
        }
        if (ct.IsCancellationRequested) throw new BeforeDispatchCanceled(ct);
        UiFrame? frame = null;
        if (db.Mock)
        {
            if (r.Action == "inspect") frame = new(1920,1080,96,"1",[
                new("ControlType.Edit","SampleEdit",true,true), new("ControlType.Button","SampleButton",true,false)]);
        }
        else
        {
            LocalPath.Below(project.Folder, project.Application);
            var payload = new
            {
                run = Path.Combine(LocalPath.Check(p.GuestRoot), "Apps", "dk-" + lease.RunId),
                app = project.Application.Replace('/', '\\'), action = r.Action, query,
                width = last?.Width, height = last?.Height, dpi = last?.Dpi, hwnd = last?.Hwnd,
                command.Element, command.Text, command.Key
            };
            var result = await Bridge.Call(p, "ui", new { job = payload, path = resultFile }, ct);
            if (result.Code != "OK") throw new VmException(result.Code);
            if (r.Action == "inspect")
            {
                if (new FileInfo(resultFile).Length > 65536) throw new VmException("LIMIT");
                frame = Disk.Read<UiFrame?>(resultFile, null);
                new History(db).Track(p, lease.RunId, resultFile);
                if (frame is not { Width: > 0, Height: > 0, Dpi: > 0, Items: not null } ||
                    !long.TryParse(frame.Hwnd, out var handle) || handle <= 0 ||
                    frame.Items.Any(x => x == null || string.IsNullOrEmpty(x.AutomationId) ||
                        x.AutomationId.Length > 128 || x.AutomationId.Any(char.IsControl) ||
                        string.IsNullOrEmpty(x.ControlType) || !x.ControlType.StartsWith("ControlType.")))
                    throw new VmException("INVALID_DATA");
            }
        }
        if (frame != null)
        {
            Disk.Write(Cache(folder), frame);
            new History(db).Track(p, lease.RunId, Cache(folder));
            return new(true, "OK", p.Id, lease.RunId, Evidence: new UiEvidence(
                frame.Width, frame.Height, frame.Dpi, frame.Items, db.Mock));
        }
        return new(true, "OK", p.Id, lease.RunId, Evidence: new { requested = r.Action, mock = db.Mock });
    }
}
