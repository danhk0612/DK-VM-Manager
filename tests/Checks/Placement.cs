using DK.Vm.Desktop;

internal static partial class Checks
{
    static void Placement()
    {
        static ScreenRect R(int x, int y, int w, int h) =>
            new() { Left = x, Top = y, Right = x + w, Bottom = y + h };
        ScreenRect fhd = R(0, 0, 1920, 1032), large = R(-3840, -520, 3840, 2064);
        var saved = R(-3500, -320, 2380, 1464);
        Assert(saved.Fit(large, out var kept) && kept.Equals(saved), "4K 200% 왼쪽 모니터의 음수 좌표 유지");
        Assert(saved.Fit(fhd, out var moved) && moved.Equals(fhd), "4K 분리 후 FHD 작업 표시줄과 제목 표시줄 확보");
        Assert(R(3850, 1900, 1190, 732).Fit(fhd, out moved) &&
            moved.Equals(R(730, 300, 1190, 732)), "우측 모니터 분리 시 남은 영역 안으로 이동");
        Assert(R(0, 0, 830, 553).Fit(R(48, 40, 1872, 1040), out moved) &&
            moved.Equals(R(48, 40, 830, 553)), "상단과 왼쪽 작업 영역 오프셋 유지");
        Assert(!saved.Fit(default, out _) && !default(ScreenRect).Fit(large, out _), "잘못된 작업 영역과 빈 창 크기 거부");
        int cases = 0;
        foreach (var area in new[] { fhd, large, R(1920, 0, 3840, 2088), R(0, -1440, 2560, 1380) })
        foreach (int scale in new[] { 100, 125, 150, 200 })
        foreach (int x in new[] { -5000, -1280, 100, 2800, 6300 })
        foreach (int y in new[] { -1440, 130, 1600 })
        {
            var test = R(x, y, 1190 * scale / 100, 732 * scale / 100);
            if (!test.Fit(area, out var actual) || actual.Left < area.Left || actual.Right > area.Right ||
                actual.Top < area.Top || actual.Bottom > area.Bottom || !actual.Fit(area, out var again) ||
                !actual.Equals(again)) throw new Exception("monitor placement");
            cases++;
        }
        Assert(cases == 240, $"배율별 모의 화면 이탈 보정 및 반복 배치 일치 {cases}건");
    }
}
