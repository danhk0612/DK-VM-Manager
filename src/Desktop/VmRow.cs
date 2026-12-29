using System.ComponentModel;

namespace DK.Vm.Desktop;

// Reuse the same item for the table, navigation and detail panels across refreshes.
internal sealed class VmRow(Profile value) : INotifyPropertyChanged
{
    public Profile Value { get; private set; } = value;
    public string Name => Value.Name;
    public string Group => string.IsNullOrWhiteSpace(Value.Group) ? "그룹 없음" : Value.Group;
    public bool Favorite => Value.Favorite;
    public bool DefaultVm => Value.Development?.VmId == Value.Id;
    public string Os => Value.State.Os;
    public Power State => Value.State.Power;
    public string PowerText => State switch
    {
        Power.Running => "실행 중",
        Power.Stopped => "종료됨",
        Power.Suspended => "일시 중단",
        _ => "미확인"
    };
    public string Symbol => State switch
    {
        Power.Running => "\uE768",
        Power.Stopped => "\uE71A",
        Power.Suspended => "\uE769",
        _ => "\uE9CE"
    };
    public string Tools => LinkText(Value.State.Tools, "실행 중");
    public string Guest => LinkText(Value.State.Auth, "연결됨");
    public string Session => LinkText(Value.State.Session, "사용 가능");
    public string Ai => Value.Ai == Access.None ? "차단" : Value.Development?.Enabled == true ? "개발 모드" : "허용";
    public string Current => Value.CurrentProject.Length == 0 ? "—" : Value.CurrentProject;
    public string Recent => Value.Recent.Length == 0 ? "—" : Value.Recent;
    public DateTimeOffset? Checked => Value.State.Checked;
    public string Time => Checked?.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
    public string Timestamp => Checked?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "검사 전";
    public string NavigationHint => $"{Name} · {PowerText}";
    public string Source => Value.FromCodex ? "CodexVM 참조" : "직접 등록";
    public string ProjectNames => Value.Projects.Length == 0 ? "등록된 프로젝트가 없습니다." :
        string.Join(", ", Value.Projects.Select(p => p.Default ? $"{p.Name} (기본)" : p.Name));
    public string Allowed => Value.Ai == Access.None ? "차단됨" :
        string.Join(", ", Enum.GetValues<Access>().Where(a => a != Access.None && Value.Ai.HasFlag(a))
            .Select(a => a switch
            {
                Access.Read => "조회", Access.Capture => "캡처", Access.Logs => "로그",
                Access.Deploy => "배포", Access.Launch => "실행", Access.Inspect => "UI 조회", Access.Input => "UI 입력", _ => "기타"
            }));
    public string? Issue => Value.State switch
    {
        { Auth: Link.Failed } => "인증 실패 · 속성에서 인증 설정을 확인하세요.",
        { Session: Link.Locked } => "게스트 잠김 · 로그인 상태를 확인하세요.",
        { Tools: Link.Missing or Link.Failed } => "Tools 연결 불가 · 게스트에서 실행 상태를 확인하세요.",
        { Session: Link.Failed or Link.Missing } => "대화형 세션을 확인할 수 없습니다.",
        { Auth: Link.Missing } => "게스트 인증 설정을 확인하세요.",
        _ => null
    };

    private static string LinkText(Link link, string ready) => link switch
    {
        Link.Ready => ready, Link.Failed => "실패", Link.Locked => "잠김",
        Link.Missing => "없음", _ => "미확인"
    };

    public bool Matches(string query)
    {
        bool Match(string text) => text.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        return query.Length == 0 || Match(Name) || Match(Os) || Match(Group) || Match(Current)
               || Value.Tags.Any(Match) || Value.Projects.Any(p => Match(p.Name));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(Profile next)
    {
        var prior = Value;
        Value = next;
        if (prior.Name != next.Name || prior.Group != next.Group || prior.Favorite != next.Favorite ||
            prior.State != next.State || prior.CurrentProject != next.CurrentProject || prior.Recent != next.Recent ||
            prior.Ai != next.Ai || prior.Development != next.Development ||
            prior.FromCodex != next.FromCodex || !prior.Projects.SequenceEqual(next.Projects))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
