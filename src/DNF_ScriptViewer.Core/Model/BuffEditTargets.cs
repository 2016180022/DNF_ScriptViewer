using System.Globalization;
using System.Text.RegularExpressions;

namespace DNF_ScriptViewer.Core.Model;

/// <summary>BuffEdit Param01의 대상 하나: BuffKey 또는 BuffGroup(그룹 ID). 둘 다 아니면 Key·Group 모두 null</summary>
public readonly record struct BuffEditTarget(string Raw, int? Key, int? Group);

/// <summary>
/// BuffEdit·BuffRemove 대상 목록 ("800001, 800002, BuffGroup(27)") 해석과 판정. 런타임(배율·버프 끝내기)·데이터 링크 탭·검증기가 같이 씀
/// </summary>
public static partial class BuffEditTargets
{
    [GeneratedRegex(@"^BuffGroup\(\s*(\d+)\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex GroupRef();

    public static List<BuffEditTarget> Parse(string? raw)
    {
        var list = new List<BuffEditTarget>();
        foreach (var part in (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var key))
                list.Add(new BuffEditTarget(part, key, null));
            else if (GroupRef().Match(part) is { Success: true } m
                     && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g))
                list.Add(new BuffEditTarget(part, null, g));
            else
                list.Add(new BuffEditTarget(part, null, null));
        }
        return list;
    }

    /// <summary>이 BuffEdit·BuffRemove가 target 버프를 대상으로 하는지 (키가 같거나, 지정한 그룹을 target이 가짐)</summary>
    public static bool Targets(BuffDef edit, BuffDef target) =>
        Parse(edit.Params.ElementAtOrDefault(0)).Any(t => t.Key == target.Key || (t.Group is int g && target.Groups.Contains(g)));
}
