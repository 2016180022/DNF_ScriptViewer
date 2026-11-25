using System.Globalization;
using DNF_ScriptViewer.Core.Expressions;
using DNF_ScriptViewer.Core.Loading;
using DNF_ScriptViewer.Core.Model;

namespace DNF_ScriptViewer.Core.Runtime;

/// <summary>
/// 식 안의 데이터 함수 한 번(getSkillValue·getSkillCoolTime)이 실제로 어떤 값으로 풀리는지.
/// 값 = Base + Grows × (Level − 1) (SkillInfo 원문 글자 그대로). 그 레벨의 Row 값이 있으면 RowValue, 항목이 없으면 셋 다 null.
/// Variant = 값을 읽은 LevelInfo ("Base" 또는 구간 세팅 VP의 "V1"·"V2")
/// </summary>
public sealed record ValueTerm(string Call, int SkillKey, string SkillName, int Level, string Item,
    string? Base, string? Grows, string? RowValue, double? Value, string Variant = "Base");

/// <summary>수치 식 하나(Param·Remain·CoolTime)의 풀이: 원문, 안의 데이터 함수 풀이, 최종 값 (계산 불가면 null)</summary>
public sealed record ExprExplain(string Label, string Text, IReadOnlyList<ValueTerm> Terms, double? Value);

/// <summary>공격 버프에 곱해지는 패시브(BuffEdit) 하나</summary>
public sealed record PassiveTerm(BuffDef Edit, SkillDef? Skill, bool Learned, ExprExplain Percent);

/// <summary>BuffIndex 한 항목의 링크: 스킬의 BuffKey 목록[Index] → BuffInfo 버프와 그 수치 풀이</summary>
public sealed record LinkBuff(int Index, int DelayMs, int? BuffKey, BuffDef? Buff,
    IReadOnlyList<ExprExplain> Params, ExprExplain? Remain,
    IReadOnlyList<PassiveTerm> Passives, double Multiplier, string? Problem);

/// <summary>BuffFrame 하나의 링크 체인: 액션의 BuffFrame → SkillInfo 스킬(사용 레벨·VP) → BuffKey들 → BuffInfo</summary>
public sealed record LinkChain(BuffFrameNode Frame, IReadOnlyList<AttackFrameNode> Parents,
    SkillDef? Skill, int Level, int VP, IReadOnlyList<LinkBuff> Buffs, string? Problem);

/// <summary>
/// 데이터 링크 풀이 (뷰어 데이터 링크 탭용). 구간 세팅(레벨·VP)으로 SkillInfo·BuffInfo의 수치를 풀어 보여 줌.
/// 런타임 계산은 바꾸지 않음 — 같은 규칙(SkillContext, BuffEdit 곱연산)으로 다시 계산해 설명만 붙임
/// </summary>
public static class DataLink
{
    /// <summary>액션 안의 모든 BuffFrame(AttackFrame 안쪽까지, 던지는 오브젝트의 정의 안까지)의 링크 체인</summary>
    public static List<LinkChain> ForAction(DataSet set, SegmentDef seg, ActionDef action)
    {
        var skills = new SkillContext(set.SkillInfo, set.Segments, seg);
        var list = new List<LinkChain>();
        void Walk(IEnumerable<ScriptNode> nodes, List<AttackFrameNode> parents)
        {
            foreach (var n in nodes)
            {
                switch (n)
                {
                    case BuffFrameNode bf: list.Add(Chain(set, skills, bf, parents.ToArray())); break;
                    case AttackFrameNode af:
                        parents.Add(af);
                        Walk(af.Children, parents);
                        // 투척: 오브젝트 정의의 AttackFrame·BuffFrame을 던진 AttackFrame 아래로 이어 붙임
                        if (af.AttackType == AttackType.ThrowObject
                            && set.ActionScript?.Objects.GetValueOrDefault(af.Attrs["Object"]?.Trim() ?? "") is { } obj
                            && parents.Count(p => p.AttackType == AttackType.ThrowObject) == 1) // 오브젝트가 다시 던지는 경우는 한 단계까지만
                            Walk(obj.Nodes, parents);
                        parents.RemoveAt(parents.Count - 1);
                        break;
                }
            }
        }
        Walk(action.Nodes, new List<AttackFrameNode>());
        return list;
    }

    private static LinkChain Chain(DataSet set, SkillContext skills, BuffFrameNode bf, IReadOnlyList<AttackFrameNode> parents)
    {
        if (bf.SkillKey is not int k) return new LinkChain(bf, parents, null, 0, 0, Array.Empty<LinkBuff>(), "SkillKey가 없음");
        var skill = skills.Skill(k);
        if (skill is null) return new LinkChain(bf, parents, null, 0, 0, Array.Empty<LinkBuff>(), $"SkillInfo에 스킬 {k}가 없음");

        var buffs = new List<LinkBuff>();
        foreach (var e in bf.BuffIndex)
        {
            if (e.Index >= skill.BuffKeys.Count)
            {
                buffs.Add(new LinkBuff(e.Index, e.DelayMs, null, null, Array.Empty<ExprExplain>(), null, Array.Empty<PassiveTerm>(), 1,
                    $"스킬 {k}의 BuffKey 목록에 {e.Index}번이 없음 ({skill.BuffKeys.Count}개)"));
                continue;
            }
            var key = skill.BuffKeys[e.Index];
            var buff = set.BuffInfo?.Buffs.GetValueOrDefault(key);
            if (buff is null)
            {
                buffs.Add(new LinkBuff(e.Index, e.DelayMs, key, null, Array.Empty<ExprExplain>(), null, Array.Empty<PassiveTerm>(), 1,
                    $"BuffInfo에 버프 {key}가 없음"));
                continue;
            }
            var pars = new List<ExprExplain>();
            for (var i = 0; i < buff.Params.Count; i++)
                if (buff.Params[i] is { } p && p.Trim().Length > 0)
                    pars.Add(Explain(skills, $"Param{i + 1:00}", p));
            var remain = buff.Remain.Trim().Length > 0 ? Explain(skills, "Remain", buff.Remain) : null;
            var passives = buff.BuffType == BuffType.Attack ? Passives(set, skills, buff) : new List<PassiveTerm>();
            var mult = 1.0;
            foreach (var pt in passives.Where(p => p.Learned)) mult *= 1 + (pt.Percent.Value ?? 0) / 100;
            buffs.Add(new LinkBuff(e.Index, e.DelayMs, key, buff, pars, remain, passives, mult, null));
        }
        return new LinkChain(bf, parents, skill, skills.Level(k), skills.VP(k), buffs, null);
    }

    /// <summary>이 공격 버프를 대상으로 하는 패시브(BuffEdit, BuffKey 또는 BuffGroup 지정) 목록 — 배우지 않은 것도 Learned=false로 포함 (런타임은 배운 것만 곱함)</summary>
    public static List<PassiveTerm> Passives(DataSet set, SkillContext skills, BuffDef target)
    {
        var list = new List<PassiveTerm>();
        foreach (var b in set.BuffInfo?.BuffList.Where(b => b.BuffType == BuffType.BuffEdit) ?? Enumerable.Empty<BuffDef>())
        {
            if (!BuffEditTargets.Targets(b, target)) continue;
            var learned = (b.SkillKey is not int sk || skills.Learned(sk)) && skills.BuffCondition(b) == true;
            var skill = b.SkillKey is int s2 ? skills.Skill(s2) : null;
            list.Add(new PassiveTerm(b, skill, learned, Explain(skills, "Param02", b.Params.ElementAtOrDefault(1) ?? "")));
        }
        return list;
    }

    /// <summary>수치 식 풀이: 안의 getSkillValue·getSkillCoolTime 호출을 스킬·레벨·항목·계산식으로 풀고 최종 값을 계산</summary>
    public static ExprExplain Explain(SkillContext skills, string label, string text)
    {
        var terms = new List<ValueTerm>();
        double? value = null;
        if (text.Trim().Length > 0 && ExprParser.TryParse(text, out var expr, out _) && expr is not null)
        {
            foreach (var call in ExprWalker.All(expr).OfType<CallExpr>())
            {
                if (call.Name is not ("getSkillValue" or "getSkillCoolTime")) continue;
                if (call.Args.ElementAtOrDefault(0) is not NumberExpr kArg) continue;
                var key = (int)kArg.Value;
                string item;
                string callText;
                if (call.Name == "getSkillValue")
                {
                    if (call.Args.ElementAtOrDefault(1) is not NumberExpr nArg) continue;
                    item = $"Value{(int)nArg.Value}";
                    callText = $"getSkillValue({key}, {(int)nArg.Value})";
                }
                else
                {
                    item = "CoolTime";
                    callText = $"getSkillCoolTime({key})";
                }
                terms.Add(Term(skills, callText, key, item));
            }
            var v = new ExprEvaluator().Eval(expr, new DataEvalHost(skills));
            if (!v.IsUnknown && v.Kind == RtKind.Number) value = v.Num;
        }
        return new ExprExplain(label, text, terms, value);
    }

    private static ValueTerm Term(SkillContext skills, string callText, int key, string item)
    {
        var skill = skills.Skill(key);
        var level = skills.Level(key);
        var info = skill?.InfoFor(item, skills.VP(key)); // 런타임 SkillContext와 같은 규칙 (VP의 Variant에 있으면 Variant)
        if (skill is null || info is null) return new ValueTerm(callText, key, skill?.Name ?? "?", level, item, null, null, null, null);

        var value = info.GetValue(item, level);
        if (info.Rows.TryGetValue(level, out var row) && row.TryGetValue(item, out var rv))
            return new ValueTerm(callText, key, skill.Name, level, item, null, null, rv, value, info.Variant);
        var bv = info.Base.GetValueOrDefault(item);
        var gv = bv is null ? null : info.Grows.GetValueOrDefault(item) ?? "0";
        return new ValueTerm(callText, key, skill.Name, level, item, bv, gv, null, value, info.Variant);
    }
}
