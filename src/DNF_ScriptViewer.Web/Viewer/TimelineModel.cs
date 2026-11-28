using DNF_ScriptViewer.Core.Loading;
using DNF_ScriptViewer.Core.Model;
using DNF_ScriptViewer.Core.Runtime;

namespace DNF_ScriptViewer.Web.Viewer;

public enum ItemKind { Bar, Line, Dot }

/// <summary>타임라인 한 칸의 그림 요소. 시간은 구간 시작 기준 ms, Lane은 트랙 안의 줄 번호</summary>
public sealed record TlItem(ItemKind Kind, int Start, int End, int Lane, string Css, string Text, string Tip);

/// <summary>트랙 하나. LaneLabels가 있으면 줄마다 이름을 붙임 (입력 트랙의 커맨드 이름). Key = 트랙 메뉴에서 켜고 끄는 이름 (TimelineModel.Tracks)</summary>
public sealed record TlRow(string Label, string? Sub, int Lanes, List<TlItem> Items, IReadOnlyList<string>? LaneLabels = null)
{
    public string Key { get; init; } = "";
    public int Height => Lanes * TimelineModel.LaneHeight + 6;
}

/// <summary>런타임 결과 → 타임라인 트랙. 결과가 바뀔 때만 한 번 만들고, 재생 중에는 다시 만들지 않음</summary>
public sealed class TimelineModel
{
    /// <summary>트랙 안 줄 하나의 높이 (2026-11-27 18 → 14: 100% 배율·높이 970에서 트랙이 많은 구간도 스크롤 없이). 막대·선·점 크기는 viewer.css와 맞춤</summary>
    public const int LaneHeight = 14;
    public const int RulerHeight = 20;

    /// <summary>Mark 대조에서 이보다 크게 어긋나면 표시 (60fps 1프레임 ≈ 17ms)</summary>
    public const int FrameMs = 17;

    public required int Duration { get; init; }
    public required List<TlRow> Rows { get; init; }

    /// <summary>트랙 목록 (위에서 아래 순서). 트랙 메뉴는 이 목록으로 켜고 끔 — 끈 트랙은 Build에서 빠짐</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Tracks = new[]
    {
        ("mark", "Mark 대조"), ("state", "상태"), ("input", "입력"), ("object", "오브젝트"),
        ("hit", "타격"), ("buff", "버프 (플레이어)"), ("debuff", "상태 이상 (허수아비)"),
    };

    /// <param name="showDelay">true면 입력을 녹화 시각에 찍고 입력 지연만큼 꼬리 표시, false(기본)면 런타임이 입력을 받은 시각에 찍음</param>
    /// <param name="hidden">트랙 메뉴에서 끈 트랙의 Key — 타임라인에서 빼고 그림 (캡처용으로 보고 싶은 트랙만 남김)</param>
    public static TimelineModel Build(DataSet set, SegmentResult r, InputSequence? input, bool showDelay = false,
        IReadOnlySet<string>? hidden = null)
    {
        var d = r.DurationMs;
        var rows = new List<TlRow>
        {
            MarkRow(r) with { Key = "mark" },
            StateRow(set, r) with { Key = "state" },
            InputRow(r, input, showDelay) with { Key = "input" },
            ObjectRow(r) with { Key = "object" },
            HitRow(r) with { Key = "hit" },
            BuffRow(Label("buff"), r.Buffs.Where(b => b.Target == BuffTarget.Player), d) with { Key = "buff" },
            BuffRow(Label("debuff"), r.Buffs.Where(b => b.Target == BuffTarget.Enemy), d) with { Key = "debuff" },
        };
        return new()
        {
            Duration = d,
            Rows = rows.Where(row => hidden is null || !hidden.Contains(row.Key)).Select(row => ClipRow(row, d)).ToList(),
        };
    }

    private static string Label(string key) => Tracks.First(t => t.Key == key).Label;

    /// <summary>
    /// 구간 끝을 넘는 그림을 자름 — 타임라인이 구간 길이보다 물리적으로 길어지지 않게.
    /// 끝을 넘는 막대는 구간 끝까지만 그리고 툴팁에 표시, 구간 끝 뒤에 시작하는 요소는 그리지 않음.
    /// 남은 버프·상태 이상은 잘라도 되고, 남은 타격은 런타임이 경고(RUN006)
    /// </summary>
    private static TlRow ClipRow(TlRow row, int duration)
    {
        var items = new List<TlItem>(row.Items.Count);
        foreach (var it in row.Items)
        {
            if (it.Start > duration) continue;
            items.Add(it.End > duration
                ? it with { End = duration, Tip = $"{it.Tip} · 구간 끝 {duration}ms에서 자름" }
                : it);
        }
        return row with { Items = items };
    }

    // 원작 Mark 시각에 세로선, 라벨은 상태 이름과 차이(시뮬레이션 - 원작). 라벨이 겹치지 않게 두 줄을 번갈아 씀
    private static TlRow MarkRow(SegmentResult r)
    {
        var items = new List<TlItem>();
        var i = 0;
        foreach (var m in r.Marks)
        {
            if (m.Mark.Time is not int mt) continue;
            var diffText = m.DiffMs is int d ? $"{d:+0;-0;0}" : "없음";
            var off = m.DiffMs is not int dd || Math.Abs(dd) > FrameMs;
            items.Add(new TlItem(ItemKind.Line, mt, mt, i % 2, off ? "mark off" : "mark",
                $"{m.Mark.State} {diffText}",
                $"원작 {mt}ms {m.Mark.State} · 시뮬레이션 {(m.SimTime?.ToString() ?? "없음")} · 차이 {diffText}ms"));
            i++;
        }
        return new TlRow("Mark 대조", "시뮬−원작", 2, items);
    }

    // 액션마다 막대. 스킬 키가 있는 액션은 다른 색, 같은 액션 재진입(Loop)은 막대 안 경계선
    private static TlRow StateRow(DataSet set, SegmentResult r)
    {
        var items = new List<TlItem>();
        foreach (var s in r.States)
        {
            var key = set.ActionScript?.Actions.GetValueOrDefault(s.State)?.Attrs["SkillKey"];
            var isSkill = !string.IsNullOrEmpty(key) && key != "None";
            items.Add(new TlItem(ItemKind.Bar, s.Start, s.End, 0, isSkill ? "state skill" : "state", s.State,
                $"{s.State} {s.Start}~{s.End}ms{(s.LoopCount > 0 ? $" · Loop {s.LoopCount}회" : "")}"));
        }
        foreach (var t in r.Transitions.Where(t => t.From == t.To))
            items.Add(new TlItem(ItemKind.Line, t.Time, t.Time, 0, "loop", "", $"{t.Time}ms {t.From} 재진입"));
        return new TlRow("상태", null, 1, items);
    }

    // 커맨드마다 한 줄. 눌림은 점(채움 = 사용, 빈 점 = 버림·안 씀), Hold는 막대. 사용/버림 상세는 디버그 창
    private static TlRow InputRow(SegmentResult r, InputSequence? input, bool showDelay)
    {
        // 기본은 런타임이 입력을 받은 시각(녹화 + 입력 지연) 기준. showDelay면 녹화 시각 기준 + 꼬리
        var shift = showDelay ? 0 : r.InputDelay;
        var cmds = new List<string>();
        int Lane(string cmd)
        {
            var i = cmds.IndexOf(cmd);
            if (i >= 0) return i;
            cmds.Add(cmd);
            return cmds.Count - 1;
        }

        var items = new List<TlItem>();
        foreach (var u in r.Inputs) Lane(u.Command);
        if (input is not null)
            foreach (var e in input.Inputs.Where(e => !e.IsEvent))
                if (e.Time is int rt && e.Hold is int h && h > 0)
                {
                    var et = rt + shift;
                    items.Add(new TlItem(ItemKind.Bar, et, et + h, Lane(e.Command), "hold", "",
                        $"{e.Command} 누르고 있음 {et}~{et + h}ms"));
                }
        foreach (var u in r.Inputs)
        {
            var (css, res) = u.Result switch
            {
                InputResult.Used => ("in used", $"사용 {u.ResultTime}ms"),
                InputResult.Discarded => ("in discarded", $"버림 {u.ResultTime}ms (상태 변경)"),
                _ => ("in unused", "안 씀"),
            };
            var rec = u.RecordedTime(r.InputDelay);
            var lane = Lane(u.Command);
            if (u.IsEvent) // 영상 사건(착지 등): 입력 지연 없음
                items.Add(new TlItem(ItemKind.Dot, u.PressTime, u.PressTime, lane, css, "", $"{u.Command} (영상 사건) {u.PressTime}ms → {res}"));
            else if (showDelay && r.InputDelay > 0)
            {
                var tip = $"{u.Command} 녹화 {rec}ms → 적용 {u.PressTime}ms (입력 지연 {r.InputDelay}ms) → {res}";
                items.Add(new TlItem(ItemKind.Bar, rec, u.PressTime, lane, "delay", "", tip));
                items.Add(new TlItem(ItemKind.Dot, rec, rec, lane, css, "", tip));
            }
            else
                items.Add(new TlItem(ItemKind.Dot, u.PressTime, u.PressTime, lane, css, "", $"{u.Command} 눌림 {u.PressTime}ms → {res}"));
        }
        return new TlRow("입력", cmds.Count == 0 ? "없음" : null, Math.Max(1, cmds.Count), items, cmds);
    }

    // 던진 오브젝트: 던진 시각 ~ 충돌(폭발) 시각 막대. 겹치면 다음 줄로 (비어 있는 첫 줄)
    private static TlRow ObjectRow(SegmentResult r)
    {
        var laneEnds = new List<int>();
        var items = new List<TlItem>();
        foreach (var o in r.Objects.OrderBy(o => o.Start))
        {
            var lane = laneEnds.FindIndex(e => e <= o.Start);
            if (lane < 0) { laneEnds.Add(0); lane = laneEnds.Count - 1; }
            var end = Math.Max(o.Impact, o.Start + 1);
            laneEnds[lane] = end;
            items.Add(new TlItem(ItemKind.Bar, o.Start, end, lane, "buff", o.Object,
                $"{o.Object} 투척 {o.Start}ms → 충돌 {o.Impact}ms ({o.Impact - o.Start}ms)"));
        }
        return new TlRow("오브젝트", r.Objects.Count == 0 ? "없음" : $"{r.Objects.Count}개", Math.Max(1, laneEnds.Count), items);
    }

    private static TlRow HitRow(SegmentResult r)
    {
        var items = r.Hits.Select(h => new TlItem(ItemKind.Line, h.Time, h.Time, 0, "hit", "",
            $"{h.Time}ms {h.BuffKey} {h.BuffName} · {h.BasePercent:N1}% × {h.Multiplier:0.###} = {h.DamagePercent:N0}%")).ToList();
        return new TlRow("타격", $"{r.Hits.Count}회 · {r.TotalDamagePercent:N0}%", 1, items);
    }

    // 버프 키마다 한 줄 (같은 버프의 갱신·중첩은 같은 줄에, Stack 레벨이 바뀌면 그 시각에 막대가 나뉨). 끝 시각이 없으면 구간 끝까지
    private static TlRow BuffRow(string label, IEnumerable<BuffSpan> spans, int duration)
    {
        var keys = new List<int>();
        var items = new List<TlItem>();
        foreach (var b in spans.OrderBy(b => b.Start))
        {
            var lane = keys.IndexOf(b.BuffKey);
            if (lane < 0) { keys.Add(b.BuffKey); lane = keys.Count - 1; }
            var end = Math.Max(b.End ?? duration, b.Start + 1);
            var name = b.Level > 1 ? $"{b.Name} Lv.{b.Level}" : b.Name;
            items.Add(new TlItem(ItemKind.Bar, b.Start, end, lane, "buff", name,
                $"{b.BuffKey} {name} {b.Start}~{(b.End?.ToString() ?? "끝까지")}ms"));
        }
        return new TlRow(label, keys.Count == 0 ? "없음" : null, Math.Max(1, keys.Count), items,
            keys.Count > 0 ? keys.Select(k => k.ToString()).ToList() : null);
    }

    /// <summary>시각 → 가로 위치(%) 문자열 (문화권과 무관하게 소수점은 '.')</summary>
    public static string Pct(double t, int duration) =>
        (duration > 0 ? t * 100.0 / duration : 0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%";

    /// <summary>눈금 간격: 화면에 보이는 길이(구간 길이 / 확대 배율)에 눈금이 14개 이하가 되게</summary>
    public static int RulerStep(int duration, double zoom)
    {
        var visible = duration / Math.Max(1, zoom);
        foreach (var s in new[] { 10, 20, 50, 100, 200, 500, 1000, 2000, 5000 })
            if (visible / s <= 14) return s;
        return 10000;
    }
}
