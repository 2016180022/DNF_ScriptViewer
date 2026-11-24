using DNF_ScriptViewer.Core.Model;
using DNF_ScriptViewer.Core.Runtime;

namespace DNF_ScriptViewer.Web.Viewer;

/// <summary>브랜치 판정(BranchProbe)의 표시 글자·CSS (스크립트 탭·스테이트 브랜치 탭이 같이 씀)</summary>
public static class ProbeView
{
    /// <summary>판정 글자</summary>
    public static string Text(ProbeRow row) => row.Status switch
    {
        ProbeStatus.True => "O",
        ProbeStatus.False => "X",
        ProbeStatus.Unknown => "?",
        ProbeStatus.Empty => "조건 없음",
        ProbeStatus.NotImplemented => "미구현",
        ProbeStatus.NoTarget => "대상 없음",
        ProbeStatus.CoolTime => $"쿨 {row.CoolRemainMs}ms",
        _ => "",
    };

    /// <summary>배지 글자: 브랜치 예정이면 앞에 붙임</summary>
    public static string Badge(ProbeRow row)
    {
        var s = Text(row);
        return row.Taken ? (s.Length > 0 ? "브랜치 예정 · " + s : "브랜치 예정") : s;
    }

    public static string Css(ProbeRow row) =>
        "st-" + row.Status.ToString().ToLowerInvariant()
        + (row.Ignored ? " ignored" : "")
        + (row.Taken ? " taken" : "");

    public static string Tip(ProbeRow row) => row.Status switch
    {
        ProbeStatus.True => "지금 조건을 만족",
        ProbeStatus.False => "지금 조건을 만족하지 않음",
        ProbeStatus.Unknown => "조건을 계산할 수 없음 (런타임은 불만족으로 봄)",
        ProbeStatus.Empty => "조건이 비어 있어 런타임이 건너뜀",
        ProbeStatus.NotImplemented => "조건은 만족하지만 미구현 액션(ActionIgnore)이라 건너뜀",
        ProbeStatus.NoTarget => "조건은 만족하지만 대상 액션이 없음",
        ProbeStatus.CoolTime => "조건은 만족하지만 대상 스킬이 쿨타임",
        _ => "",
    } + (row.Taken ? " / 이 액션을 나갈 브랜치 (브랜치 예정)" : "");

    /// <summary>조건 조각의 글자색 CSS: 만족 초록, 불만족 빨강, 계산 불가 주황</summary>
    public static string PartCss(CondPart p) =>
        !p.Atom || p.Value is not { } v ? "" : v.IsUnknown ? "cp-unknown" : v.IsTruthy ? "cp-ok" : "cp-ng";

    /// <summary>블록 이름과 창: "NormalBranch 170~265" / 액션 맨 위는 "맨 위 (항상)"</summary>
    public static string Block(BranchBlockNode? b) =>
        b is null ? "맨 위 (항상)" : $"{b.Element} {Raw(b.StartTime)}~{(b.EndTime.Kind == TimeKind.Empty ? "끝" : Raw(b.EndTime))}";

    private static string Raw(TimeValue tv) => tv.Raw.Trim().Length == 0 ? "?" : tv.Raw.Trim();

    /// <summary>XML 속성값으로 이스케이프 (&amp;, &lt;만 — 원문 작성 규칙)</summary>
    public static string EscapeAttr(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;");
}
