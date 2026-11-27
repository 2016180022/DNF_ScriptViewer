using System.Globalization;
using DNF_ScriptViewer.Core.Diagnostics;

namespace DNF_ScriptViewer.Core.Model;

// ===================== SkillInfo =====================

/// <summary>레벨 L의 값 = Base + Grows × (L - 1). Row가 있으면 그 레벨은 Row 값</summary>
public sealed record LevelInfoDef(string Variant,
    IReadOnlyDictionary<string, string> Base,
    IReadOnlyDictionary<string, string> Grows,
    IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> Rows,
    SourceRef Src)
{
    /// <summary>이 이름의 값이 있는지 (Base 또는 Row)</summary>
    public bool HasValue(string name) => Base.ContainsKey(name) || Rows.Values.Any(r => r.ContainsKey(name));

    /// <summary>레벨 값 계산. 숫자가 아니면 null ("Null", "-" 등)</summary>
    public double? GetValue(string name, int level)
    {
        if (Rows.TryGetValue(level, out var row) && row.TryGetValue(name, out var rv)) return Num(rv);
        if (!Base.TryGetValue(name, out var bv)) return null;
        var b = Num(bv);
        if (b is null) return null;
        var g = Grows.TryGetValue(name, out var gv) ? Num(gv) ?? 0 : 0;
        var v = b.Value + g * (level - 1);
        // 1레벨 값이 정수인 항목은 반올림 (SkillInfo 머리말)
        return b.Value == Math.Floor(b.Value) ? Math.Round(v, MidpointRounding.AwayFromZero) : v;
    }

    private static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}

public sealed record EvolutionDef(int Type, string Name, SourceRef Src);

public sealed record SkillDef(int Key, string Name, string Type, int MaxLevel, int? RequiredLevel,
    IReadOnlyList<int> BuffKeys, IReadOnlyList<LevelInfoDef> LevelInfos, IReadOnlyList<EvolutionDef> Evolutions,
    SourceRef Src)
{
    public LevelInfoDef? BaseLevelInfo => LevelInfos.FirstOrDefault(l => l.Variant == "Base") ?? LevelInfos.FirstOrDefault();

    /// <summary>VP 선택 시 그 VP의 LevelInfo (Variant="V{vp}"). VP 0이거나 없으면 null</summary>
    public LevelInfoDef? VariantInfo(int vp) => vp > 0 ? LevelInfos.FirstOrDefault(l => l.Variant == $"V{vp}") : null;

    /// <summary>항목 값을 읽을 LevelInfo: 선택한 VP의 Variant에 그 항목이 있으면 Variant, 없으면 Base (Variant에는 바뀐 값만 적음)</summary>
    public LevelInfoDef? InfoFor(string item, int vp) =>
        VariantInfo(vp) is { } v && v.HasValue(item) ? v : BaseLevelInfo;
}

public sealed class SkillInfoData
{
    public string File { get; init; } = "";
    public List<SkillDef> SkillList { get; } = new();
    public Dictionary<int, SkillDef> Skills { get; } = new();
}

// ===================== BuffInfo =====================

/// <summary>Groups: BuffGroup FLAG 목록. MaxBuffLevel: Stack의 최대 레벨. Condition: 버프가 적용되는 조건(데이터 함수만, 비어 있으면 항상)</summary>
public sealed record BuffDef(int Key, string Name, BuffType BuffType, string BuffTypeRaw, IReadOnlyList<int> Groups, int? SkillKey,
    string Remain, StackType StackType, string StackTypeRaw, int? MaxBuffLevel, string Condition, string Desc,
    // Params: Param01부터 순서대로 (빠진 번호는 null)
    IReadOnlyList<string?> Params, SourceRef Src)
{
    /// <summary>같은 그룹 판정: 그룹이 하나라도 겹치면 같음. 어느 한쪽이라도 그룹이 비어 있으면 같은 버프 키일 때만</summary>
    public bool SameGroup(BuffDef other) =>
        Groups.Count == 0 || other.Groups.Count == 0 ? Key == other.Key : Groups.Any(other.Groups.Contains);
}

public sealed class BuffInfoData
{
    public string File { get; init; } = "";
    public List<BuffDef> BuffList { get; } = new();
    public Dictionary<int, BuffDef> Buffs { get; } = new();
}

// ===================== Segments =====================

/// <summary>녹화 영상. InputDelay: 녹화의 키 입력 표시보다 게임이 늦게 반응하는 시간(ms) — 런타임은 입력을 이만큼 늦게 등록 (없으면 0)</summary>
public sealed record VideoDef(string Id, string Source, int? InputDelay, SourceRef Src)
{
    public const string YouTubePrefix = "youtube:";

    /// <summary>Source가 "youtube:{영상 ID}"이고 ID 형식(11자 영문·숫자·-·_)이 맞으면 그 ID, 아니면 null</summary>
    public string? YouTubeId
    {
        get
        {
            var s = Source.Trim();
            if (!s.StartsWith(YouTubePrefix, StringComparison.Ordinal)) return null;
            var id = s[YouTubePrefix.Length..];
            return id.Length == 11 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;
        }
    }
}

/// <summary>스킬별 세팅. DefaultSetting(공통)과 구간 Setting(우선)이 같은 형식</summary>
public sealed record SkillSetting(int? Skill, int? Level, int? VP, SourceRef Src);

public sealed record StartVariable(string Name, string Value, SourceRef Src);

/// <summary>원작 측정값 — 구간 시작 기준 ms, 상태 변경만</summary>
public sealed record MarkDef(int? Time, string State, SourceRef Src);

/// <summary>
/// 구간. 영상이 있으면 길이 = VideoEnd − VideoStart, 영상이 없는 구간(Video 생략)은 Duration 속성으로 길이를 적음
/// </summary>
public sealed record SegmentDef(string Name, int? Order, string Combo, string Video,
    int? VideoStart, int? VideoEnd, int? Duration, string Input,
    IReadOnlyList<SkillSetting> Settings, string StartState, IReadOnlyList<StartVariable> StartVariables,
    IReadOnlyList<MarkDef> Marks, SourceRef Src)
{
    /// <summary>원작 녹화가 있는 구간 (Video 지정)</summary>
    public bool HasVideo => Video.Length > 0;

    /// <summary>구간 길이(ms) 원본 하나: 영상이 있으면 VideoEnd − VideoStart, 없으면 Duration. 둘 다 없으면 null</summary>
    public int? DurationMs => HasVideo
        ? (VideoStart is int s && VideoEnd is int e ? e - s : null)
        : Duration;
}

public sealed class SegmentsData
{
    public string File { get; init; } = "";
    public List<VideoDef> Videos { get; } = new();
    public List<SkillSetting> DefaultSettings { get; } = new();
    public List<SegmentDef> Segments { get; } = new();
}

// ===================== 입력 시퀀스 =====================

/// <summary>
/// Hold가 있으면 Time~Time+Hold 동안 KeyDown 참.
/// IsEvent = 키 입력이 아니라 영상에서 잰 사건(&lt;Event Time Name /&gt;, 착지 Land 등) — 입력 지연을 적용하지 않고, 상태가 바뀌어도 버리지 않음
/// </summary>
public sealed record InputEvent(int? Time, string Command, int? Hold, SourceRef Src, bool IsEvent = false);

public sealed class InputSequence
{
    public string File { get; init; } = "";
    public string Name { get; init; } = "";
    public List<InputEvent> Inputs { get; } = new();
}
