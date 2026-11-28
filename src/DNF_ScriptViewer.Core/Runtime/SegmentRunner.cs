using System.Globalization;
using DNF_ScriptViewer.Core.Diagnostics;
using DNF_ScriptViewer.Core.Expressions;
using DNF_ScriptViewer.Core.Loading;
using DNF_ScriptViewer.Core.Model;

namespace DNF_ScriptViewer.Core.Runtime;

/// <summary>
/// 런타임: 구간 하나를 1ms 틱으로 끝까지 선계산.
/// 틱 순서 = ① 끝난 버프 제거 ② 장전 ③ 이 시각의 입력 눌림 등록 ④ 예약된 타격 ⑤ 현재 액션의 이 시각 줄 실행 ⑥ 브랜치 평가(파일 순서, 처음 참인 것)
/// ⑦ 장전 타이머 시작. 브랜치를 타면 이전 액션의 Escape 줄 → 새 액션 진입(쿨타임 시작) → 새 액션의 0ms 줄을 같은 틱에 실행. 전이는 한 틱에 한 번
/// </summary>
public static class SegmentRunner
{
    /// <summary>EndTime이 비어 있을 때 쓰는 임시값 (반드시 RUN001 경고)</summary>
    public const int TempEndTimeMs = 500;
    /// <summary>구간 길이(영상 VideoStart·VideoEnd 또는 Duration)가 없을 때 쓰는 임시값</summary>
    public const int TempDurationMs = 10000;

    public static SegmentResult Run(DataSet set, SegmentDef segment, InputSequence? input) =>
        new Sim(set, segment, input).Run();
}

internal sealed class Sim : IEvalHost
{
    private sealed class Press
    {
        public required InputEvent E;
        public int Time;
        public int HoldEnd;
        public bool Pending;
        public bool Done;
    }

    /// <summary>지금 걸려 있는 버프 하나 (플레이어 Buff 또는 허수아비 Debuff). SpanIndex = 결과 Buffs의 지금 줄</summary>
    private sealed class ActiveBuff
    {
        public required BuffDef Def;
        public BuffTarget Target;
        public int? End;
        public int Level;
        public int SpanIndex;
    }

    private sealed class Recharge
    {
        public required string Var;
        public double Max;
        public int Period;
        public int? TimerEnd;
        public SourceRef Src;
    }

    /// <summary>예약된 타격. Via = 오브젝트가 낸 타격이면 그 오브젝트를 던진 줄</summary>
    private readonly record struct PendingHit(int Time, int SkillKey, int Index, SourceRef Src, SourceRef? Via);

    private readonly DataSet _set;
    private readonly ActionScriptData _a;
    private readonly SegmentDef _seg;
    private readonly SegmentResult _r;
    private readonly SkillContext _skills;
    private readonly DataEvalHost _dataHost;
    private readonly ExprEvaluator _ev = new();
    private readonly HashSet<string> _warned = new();
    private readonly Dictionary<string, RtValue> _vars = new();
    private readonly Dictionary<string, RtValue> _consts = new();
    /// <summary>계산 제외 캐릭터 변수(Ignore="True") — Variable 줄을 계산하지 않음</summary>
    private readonly HashSet<string> _ignoredVars = new();
    private readonly List<Press> _presses = new();
    private readonly Dictionary<int, int> _cool = new();
    private readonly List<ActiveBuff> _activeBuffs = new();
    private readonly List<PendingHit> _pending = new();
    private readonly List<AttackFrameNode> _activated = new();
    private readonly HashSet<SourceRef> _skippedThisState = new();
    private readonly List<Recharge> _recharges = new();
    private readonly Dictionary<int, double> _multiplier = new();
    private readonly int _duration;

    private int _t;
    private ActionDef? _cur;
    private int _enter;
    private int _loop;

    public Sim(DataSet set, SegmentDef seg, InputSequence? input)
    {
        _set = set;
        _seg = seg;
        _a = set.ActionScript ?? new ActionScriptData();
        _duration = seg.DurationMs is int d && d > 0 ? d : SegmentRunner.TempDurationMs;
        var delay = set.Segments?.Videos.FirstOrDefault(v => v.Id == seg.Video)?.InputDelay ?? 0;
        _r = new SegmentResult { Segment = seg.Name, DurationMs = _duration, InputDelay = Math.Max(0, delay) };
        _skills = new SkillContext(set.SkillInfo, set.Segments, seg, (key, msg) => WarnOnce("RUN003", key, seg.Src, msg));
        _dataHost = new DataEvalHost(_skills);

        if (seg.DurationMs is not > 0)
            _r.Warnings.Warn("RUN001", seg.Src, $"구간 길이(VideoStart·VideoEnd 또는 Duration)가 없어 임시값 {SegmentRunner.TempDurationMs}ms로 계산");

        InitVariables();
        InitInputs(input);
        InitRecharges();
    }

    // ============================ 초기화 ============================

    private void InitVariables()
    {
        foreach (var cv in _a.Variables)
        {
            var v = RtValue.ParseLiteral(cv.Value);
            if (v is null) WarnOnce("RUN003", $"var:{cv.Name}", cv.Src, $"캐릭터 변수 {cv.Name}의 값 \"{cv.Value}\"를 읽을 수 없어 None으로 계산");
            _vars[cv.Name] = v ?? RtValue.None;
        }
        foreach (var sv in _seg.StartVariables)
        {
            if (!_vars.ContainsKey(sv.Name)) continue; // 검증기 SEG005
            _vars[sv.Name] = RtValue.ParseLiteral(sv.Value) ?? _vars[sv.Name];
        }
        foreach (var (k, v) in _vars) _r.InitialVars[k] = v;
        foreach (var cv in _a.Variables.Where(v => v.Ignore)) _ignoredVars.Add(cv.Name);

        foreach (var c in _a.Constants)
        {
            var v = RtValue.ParseLiteral(c.Value);
            if (c.Value.Trim().Length == 0 || v is null)
            {
                _r.Warnings.Warn("RUN001", c.Src, $"상수 {c.Name}의 Value가 비어 있어 임시값 0으로 계산");
                v = RtValue.Of(0);
            }
            _consts[c.Name] = v.Value;
        }
    }

    private void InitInputs(InputSequence? input)
    {
        if (input is null)
        {
            _r.Warnings.Warn("RUN004", _seg.Src, $"입력 시퀀스({_seg.Input})가 없어 입력 없이 계산");
            return;
        }
        // 입력 지연: 녹화의 키 표시 시각 + 영상의 InputDelay에 눌림을 등록 (Hold 구간도 같이 밀림).
        // 영상 사건(<Event>, 착지 등)은 영상에서 잰 시각 그대로 (지연 없음)
        foreach (var e in input.Inputs.Where(e => e.Time is >= 0).OrderBy(e => e.Time))
        {
            var delay = e.IsEvent ? 0 : _r.InputDelay;
            _presses.Add(new Press { E = e, Time = e.Time!.Value + delay, HoldEnd = e.Time!.Value + delay + (e.Hold ?? 0) });
        }
    }

    /// <summary>장전(StockRecharge): 배운 스킬이면 구간 시작부터 상시 적용</summary>
    private void InitRecharges()
    {
        if (_set.BuffInfo is null) return;
        foreach (var b in _set.BuffInfo.BuffList.Where(b => b.BuffType == BuffType.StockRecharge))
        {
            if (b.SkillKey is int sk && !_skills.Learned(sk)) continue;
            if (!BuffOn(b)) continue;
            var name = b.Params.ElementAtOrDefault(0)?.Trim() ?? "";
            if (!_vars.ContainsKey(name)) continue; // 검증기 LNK009
            var max = EvalData(b.Params.ElementAtOrDefault(1), b.Src, $"버프 {b.Key} Param02");
            var period = (int)Math.Round(EvalData(b.Params.ElementAtOrDefault(2), b.Src, $"버프 {b.Key} Param03"));
            if (period <= 0)
            {
                WarnOnce("RUN003", $"recharge:{b.Key}", b.Src, $"버프 {b.Key} {b.Name}: 장전 시간이 0 이하라 장전하지 않음");
                continue;
            }
            _recharges.Add(new Recharge { Var = name, Max = max, Period = period, Src = b.Src });
        }
    }

    // ============================ 실행 ============================

    public SegmentResult Run()
    {
        if (!_a.Actions.TryGetValue(_seg.StartState, out var start))
        {
            _r.Warnings.Warn("RUN003", _seg.Src, $"시작 State {_seg.StartState}가 없어 계산하지 않음");
            return _r;
        }

        _t = 0;
        Enter(start);
        for (_t = 0; _t <= _duration; _t++)
        {
            ExpireBuffs();
            RechargeTick();
            RegisterPresses();
            FireHits();
            var lt = _t - _enter;
            if (lt > 0)
            {
                RunNodes(lt);
                EvaluateBranches(lt);
            }
            RechargeStart();
        }
        Finish();
        return _r;
    }

    private void Finish()
    {
        _t = _duration;
        CloseState();
        WarnLeftoverHits();
        foreach (var p in _presses.Where(p => !p.Done))
            _r.Inputs.Add(new InputUse(p.Time, p.E.Command, InputResult.Unused, null, p.E.Src, null, p.E.IsEvent));
        _r.Inputs.Sort((x, y) => x.PressTime.CompareTo(y.PressTime));

        // Mark 대조: Mark 순서대로, 앞 Mark와 짝지은 상태 다음부터 같은 상태로 처음 "바뀐" 시각
        // (같은 액션으로 다시 들어간 것 — Loop·안전장치 재진입 — 은 상태 변경이 아니므로 제외. Mark는 상태 변경만 기록)
        var idx = 0;
        foreach (var m in _seg.Marks)
        {
            int? sim = null;
            for (var j = idx; j < _r.States.Count; j++)
            {
                if (_r.States[j].State != m.State) continue;
                if (j > 0 && _r.States[j - 1].State == m.State) continue;
                sim = _r.States[j].Start;
                idx = j + 1;
                break;
            }
            _r.Marks.Add(new MarkCompare(m, sim));
        }
    }

    /// <summary>
    /// 구간 끝 뒤로 예약된 타격은 계산하지 않음 → BuffFrame 줄마다 경고 1개 (횟수·시각 범위).
    /// 버프·상태 이상은 구간 끝에서 잘라도 되므로 경고하지 않음
    /// </summary>
    private void WarnLeftoverHits()
    {
        foreach (var g in _pending.Where(h => h.Time > _duration && IsAttack(h)).GroupBy(h => h.Src))
        {
            var times = g.Select(h => h.Time).OrderBy(t => t).ToList();
            var range = times.Count == 1 ? $"{times[0]}ms" : $"{times[0]}~{times[^1]}ms";
            _r.Warnings.Warn("RUN006", g.Key,
                $"구간 끝({_duration}ms) 뒤에 타격 {times.Count}회({range})가 남아 계산하지 않음 — 구간 길이 확인");
        }
    }

    /// <summary>예약된 효과가 적용될 타격(Attack)인지 — Fire와 같은 데이터 링크 풀이, 경고 없이</summary>
    private bool IsAttack(PendingHit h) =>
        _skills.Skill(h.SkillKey) is { } s && h.Index < s.BuffKeys.Count
        && _set.BuffInfo?.Buffs.GetValueOrDefault(s.BuffKeys[h.Index]) is { BuffType: BuffType.Attack } b
        && _skills.BuffCondition(b) == true;

    // ---------- 상태 진입·전이 ----------

    private int _stateStart;

    private void CloseState()
    {
        if (_cur is not null) _r.States.Add(new StateSpan(_cur.Name, _stateStart, _t, _loop, _cur.Src));
    }

    private void Enter(ActionDef a)
    {
        var sameAction = _cur == a;
        CloseState();
        _loop = sameAction ? _loop + 1 : 0;
        _cur = a;
        _enter = _t;
        _stateStart = _t;
        _activated.Clear();
        _skippedThisState.Clear();
        StartCoolTime(a);
        RunNodes(0);
    }

    /// <summary>
    /// 쿨타임: 스킬 키 단위. 값과 시작 시점은 들어간 액션의 CoolTime (숫자 ms 또는 식).
    /// None은 타이머를 만들지 않고, Continue는 앞 액션의 쿨타임을 이어감
    /// </summary>
    private void StartCoolTime(ActionDef a)
    {
        if (a.SkillKey is not int k) return;
        var ct = a.CoolTime.Trim();
        if (ct.Length == 0)
        {
            WarnOnce("RUN001", $"cool:{a.Name}", a.Src, $"스킬 액션 {a.Name}의 CoolTime이 비어 있어 쿨타임 없이 계산");
            return;
        }
        if (ct is "None" or "Continue") return;
        var ms = int.TryParse(ct, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n : (int)Math.Round(_ev.Eval(ct, this).AsNumber);
        _cool[k] = _t + ms;
        if (ms > 0) _r.CoolTimes.Add(new CoolTimeSpan(k, a.Name, _t, _t + ms, a.Src)); // 0ms(스탠바이 투척 등)는 기록하지 않음
    }

    private void Transition(ActionDef target, BranchNode br, int index)
    {
        var cur = _cur!;
        // 이전 액션을 나갈 때(Escape): 액션의 줄 → 발동한 AttackFrame 안의 줄
        foreach (var v in cur.Nodes.OfType<VariableNode>().Where(v => v.StartTime.Kind == TimeKind.Escape)) ApplyVariable(v);
        foreach (var af in _activated)
            foreach (var v in af.Children.OfType<VariableNode>().Where(v => v.StartTime.Kind == TimeKind.Escape)) ApplyVariable(v);
        // 액션을 나갈 때 거는 버프 (Ex. 시전이 끝나는 순간부터 지속 시간 시작)
        foreach (var bf in cur.Nodes.OfType<BuffFrameNode>()
                     .Where(b => b.Attrs.Has("StartTime") && b.StartTime.Kind == TimeKind.Escape))
            if (Cond(bf.Condition)) ScheduleBuffFrame(bf, _t);

        _r.Transitions.Add(new Transition(_t, cur.Name, target.Name, index, br.Condition, br.Src));

        // 선입력: 상태가 바뀌면 쓰지 않은 눌림은 버림. 영상 사건(착지 등)은 쓸 때까지 유지
        foreach (var p in _presses.Where(p => p.Pending && !p.E.IsEvent))
        {
            p.Pending = false;
            p.Done = true;
            _r.Inputs.Add(new InputUse(p.Time, p.E.Command, InputResult.Discarded, _t, p.E.Src, null));
        }
        Enter(target);
    }

    // ---------- 액션의 줄 실행 ----------

    private void RunNodes(int lt)
    {
        var a = _cur!;
        foreach (var n in a.Nodes)
        {
            switch (n)
            {
                case VariableNode v when v.StartTime.Kind != TimeKind.Escape:
                {
                    var s = Time(v.StartTime, v.Src, "Variable StartTime", 0);
                    var ranged = v.EndTime.Kind is TimeKind.Ms or TimeKind.ActionEnd;
                    if (ranged ? (s <= lt && lt <= Time(v.EndTime, v.Src, "Variable EndTime", 0)) : lt == s)
                        ApplyVariable(v);
                    break;
                }
                case AttackFrameNode af:
                    if (lt == Time(af.StartTime, af.Src, "AttackFrame StartTime", 0)) Activate(af, _t);
                    break;
                case BuffFrameNode bf:
                {
                    var s = bf.Attrs.Has("StartTime") ? Time(bf.StartTime, bf.Src, "BuffFrame StartTime", 0) : 0;
                    if (lt == s && Cond(bf.Condition)) ScheduleBuffFrame(bf, _t);
                    break;
                }
                // Move: 위치는 계산하지 않음 (기록만). Func 참조·브랜치는 EvaluateBranches에서
            }
        }
    }

    private void ApplyVariable(VariableNode v)
    {
        if (_ignoredVars.Contains(v.Name)) return; // 계산 제외 변수 (Height 등): 식은 기록으로만 남고 계산하지 않음
        if (!Cond(v.Condition)) return;
        if (_consts.ContainsKey(v.Name)) return; // 상수는 바꾸지 않음 (검증기 AS010)
        if (v.Value.Trim().Length == 0)
        {
            WarnOnce("RUN005", $"empty:{v.Src}", v.Src, $"{_cur?.Name} <Variable {v.Name}>의 Value가 비어 있어 건너뜀");
            return;
        }
        Set(v.Name, _ev.Eval(v.Value, this), v.Src);
    }

    private void Set(string name, RtValue value, SourceRef src)
    {
        var old = _vars.GetValueOrDefault(name, RtValue.None);
        _vars[name] = value;
        if (old != value) _r.Vars.Add(new VarChange(_t, name, old, value, src));
    }

    // ---------- 공격·버프 ----------

    /// <summary>
    /// AttackFrame 발동: 그 시점에 범위를 독립적으로 판정 (캐릭터 이동·액션 변경과 무관하게 끝까지 맞음). 안의 AttackFrame도 같음.
    /// via = 오브젝트의 AttackFrame이면 그 오브젝트를 던진 줄
    /// </summary>
    private void Activate(AttackFrameNode af, int at, SourceRef? via = null)
    {
        if (!Cond(af.Condition)) return;
        if (af.AttackType == AttackType.ThrowObject)
        {
            _activated.Add(af); // 투척 줄 안의 Escape Variable(스택 초기화 등)은 액션을 나갈 때 실행
            Throw(af, at);
            return;
        }
        _activated.Add(af);
        foreach (var child in af.Children)
        {
            switch (child)
            {
                case BuffFrameNode bf:
                {
                    if (!Cond(bf.Condition)) break;
                    var off = bf.Attrs.Has("StartTime") ? Time(bf.StartTime, bf.Src, "BuffFrame StartTime", 0) : 0;
                    if (af.AttackType == AttackType.RepeatAttack)
                    {
                        // 지속 공격: StartTime에 첫 타, RepeatTick마다 RepeatCount번 (Ex. 160 × 10 → StartTime, +160, …, +1440ms에 10번)
                        if (!int.TryParse(af.Attrs["RepeatTick"], out var tick) || tick <= 0
                            || !int.TryParse(af.Attrs["RepeatCount"], out var count) || count <= 0)
                        {
                            WarnOnce("RUN003", $"tick:{af.Src}", af.Src, "RepeatAttack의 RepeatTick·RepeatCount가 0보다 큰 정수가 아니라 타격하지 않음");
                            break;
                        }
                        for (var k = 0; k < count; k++) ScheduleBuffFrame(bf, at + off + k * tick, via);
                    }
                    else ScheduleBuffFrame(bf, at + off, via);
                    break;
                }
                case AttackFrameNode nested:
                    Activate(nested, at + Time(nested.StartTime, nested.Src, "AttackFrame StartTime", 0), via);
                    break;
                case VariableNode { StartTime.Kind: not TimeKind.Escape } v:
                    WarnOnce("RUN003", $"afvar:{v.Src}", v.Src, "AttackFrame 안의 Variable은 Escape만 계산함");
                    break;
            }
        }
    }

    /// <summary>
    /// 오브젝트 투척 (AttackType="ThrowObject"): ImpactDelay(던진 순간 → 충돌, 영상 측정값) 뒤에 오브젝트의 AttackFrame을 실행.
    /// 중력·탄도는 계산하지 않음 (ThrowAngle·ThrowSpeed·CollideType은 기록용). 오브젝트 안의 시간은 충돌 순간 기준이고,
    /// 조건(일반·강화 등)은 지금(던지는 순간)의 값으로 판정 — 던진 뒤 액션을 나가며 바뀌는 값의 영향을 받지 않음
    /// </summary>
    private void Throw(AttackFrameNode af, int at)
    {
        var name = af.Attrs["Object"]?.Trim() ?? "";
        if (!_a.Objects.TryGetValue(name, out var obj)) return; // 검증기 AS021
        var impact = at + Math.Max(0, Time(TimeValue.Parse(af.Attrs["ImpactDelay"]), af.Src, "ImpactDelay", 0));
        _r.Objects.Add(new ObjectSpan(obj.Name, at, impact, af.Src));
        foreach (var child in obj.Nodes.OfType<AttackFrameNode>())
            Activate(child, impact + Time(child.StartTime, child.Src, "AttackFrame StartTime", 0), af.Src);
    }

    private void ScheduleBuffFrame(BuffFrameNode bf, int at, SourceRef? via = null)
    {
        if (bf.SkillKey is not int k) return; // 검증기 LNK001
        foreach (var e in bf.BuffIndex)
        {
            var hit = new PendingHit(at + e.DelayMs, k, e.Index, bf.Src, via);
            if (hit.Time <= _t) Fire(hit);
            else _pending.Add(hit);
        }
    }

    private void FireHits()
    {
        if (_pending.Count == 0) return;
        var due = _pending.Where(h => h.Time == _t).ToList();
        if (due.Count == 0) return;
        _pending.RemoveAll(h => h.Time == _t);
        foreach (var h in due) Fire(h);
    }

    /// <summary>데이터 링크: BuffFrame(스킬 키, BuffIndex) → SkillInfo BuffKey 목록 → BuffInfo</summary>
    private void Fire(PendingHit h)
    {
        var skill = _skills.Skill(h.SkillKey);
        if (skill is null || h.Index >= skill.BuffKeys.Count) return; // 검증기 LNK001·LNK003
        var key = skill.BuffKeys[h.Index];
        if (_set.BuffInfo?.Buffs.GetValueOrDefault(key) is not { } buff) return; // 검증기 LNK004
        if (!BuffOn(buff)) return;

        switch (buff.BuffType)
        {
            case BuffType.Attack:
                _r.Hits.Add(new HitRecord(_t, h.SkillKey, key, buff.Name,
                    EvalData(buff.Params.ElementAtOrDefault(0), buff.Src, $"버프 {key} Param01"), Multiplier(buff), h.Src, h.Via));
                break;
            case BuffType.Debuff:
                // 상태 이상: 허수아비에 걸림 (피해 계산에는 쓰지 않음)
                ApplyBuff(buff, BuffTarget.Enemy, h.Src, h.Via);
                break;
            case BuffType.Buff:
                ApplyBuff(buff, BuffTarget.Player, h.Src, h.Via);
                break;
            case BuffType.BuffRemove:
                // 버프 끝내기: Param01 대상(BuffKey·BuffGroup) 중 지금 걸려 있는 버프(플레이어·허수아비)를 이 시각에 끝냄. 없으면 아무 일 없음
                foreach (var a in _activeBuffs.Where(a => BuffEditTargets.Targets(buff, a.Def)).ToList())
                    EndBuff(a);
                break;
            default:
                WarnOnce("RUN003", $"bufftype:{key}", h.Src, $"버프 {key} {buff.Name}({buff.BuffTypeRaw})는 BuffFrame으로 거는 종류가 아님");
                break;
        }
    }

    /// <summary>버프 Condition(데이터 함수만)이 참인지. 계산할 수 없으면 경고하고 적용하지 않음</summary>
    private bool BuffOn(BuffDef b)
    {
        var on = _skills.BuffCondition(b);
        if (on is null)
            WarnOnce("RUN003", $"cond:{b.Key}", b.Src, $"버프 {b.Key} {b.Name}: Condition을 계산할 수 없어 적용하지 않음 (\"{b.Condition}\")");
        return on == true;
    }

    private int? RemainEnd(BuffDef b) =>
        b.Remain.Trim().Length == 0 ? null : _t + (int)Math.Round(EvalData(b.Remain, b.Src, $"버프 {b.Key} Remain"));

    /// <summary>
    /// 버프 걸기 (플레이어 Buff·허수아비 Debuff 공통). 같은 대상에 그룹이 겹치는 버프가 걸려 있으면 StackType으로 정함:
    /// None = 검사 없이 새로 적용, Refresh = 적용하지 않음, Replace = 같은 버프면 적용하지 않고 다른 버프면 그 버프를 끝내고 교체,
    /// Stack = 레벨 +1(MaxBuffLevel까지)·지속 시간 갱신, 최대면 레벨 유지·지속 시간만 갱신.
    /// 레벨이 바뀌면 지금 줄을 이 시각에 끝내고 새 레벨 줄을 이어 붙임 (타임라인에서 레벨 변화가 보이게)
    /// </summary>
    private void ApplyBuff(BuffDef b, BuffTarget target, SourceRef src, SourceRef? via = null)
    {
        var end = RemainEnd(b);
        var level = 1;
        var same = b.StackType == StackType.None ? null
            : _activeBuffs.FirstOrDefault(a => a.Target == target && a.Def.SameGroup(b));
        if (same is not null)
        {
            switch (b.StackType)
            {
                case StackType.Refresh:
                    return;
                case StackType.Replace:
                    if (same.Def.Key == b.Key) return;
                    EndBuff(same);
                    break;
                case StackType.Stack:
                    var max = Math.Max(1, b.MaxBuffLevel ?? 1); // 없으면 검증기 BI004
                    if (same.Level >= max && same.Def.Key == b.Key)
                    {
                        same.End = end;
                        _r.Buffs[same.SpanIndex] = _r.Buffs[same.SpanIndex] with { End = end };
                        return;
                    }
                    level = Math.Min(same.Level + 1, max);
                    if (same.Def.Key == b.Key && _r.Buffs[same.SpanIndex].Start == _t)
                    {
                        // 같은 틱에 다시 걸림: 길이 0인 줄을 만들지 않고 지금 줄의 레벨만 올림
                        same.Level = level;
                        same.End = end;
                        _r.Buffs[same.SpanIndex] = _r.Buffs[same.SpanIndex] with { End = end, Level = level };
                        return;
                    }
                    EndBuff(same);
                    break;
                default: // Unset·Unknown은 None처럼 (검증기 BI003)
                    break;
            }
        }
        _r.Buffs.Add(new BuffSpan(b.Key, b.Name, target, _t, end, src, level, via));
        _activeBuffs.Add(new ActiveBuff { Def = b, Target = target, End = end, Level = level, SpanIndex = _r.Buffs.Count - 1 });
    }

    /// <summary>걸려 있는 버프를 지금 시각에 끝냄 (교체·레벨 변경)</summary>
    private void EndBuff(ActiveBuff a)
    {
        a.End = _t;
        _r.Buffs[a.SpanIndex] = _r.Buffs[a.SpanIndex] with { End = _t };
        _activeBuffs.Remove(a);
    }

    private void ExpireBuffs() => _activeBuffs.RemoveAll(a => a.End is int e && e <= _t);

    private bool HasPlayerBuff(int key) =>
        _activeBuffs.Any(a => a.Target == BuffTarget.Player && a.Def.Key == key && (a.End is null || a.End > _t));

    /// <summary>패시브 공격력 증가(BuffEdit, 배운 스킬만)의 곱연산 배율. 대상은 BuffKey 또는 BuffGroup(그룹 ID)</summary>
    private double Multiplier(BuffDef target)
    {
        if (_multiplier.TryGetValue(target.Key, out var m)) return m;
        m = 1;
        foreach (var b in _set.BuffInfo?.BuffList.Where(b => b.BuffType == BuffType.BuffEdit) ?? Enumerable.Empty<BuffDef>())
        {
            if (b.SkillKey is int sk && !_skills.Learned(sk)) continue;
            if (!BuffEditTargets.Targets(b, target) || !BuffOn(b)) continue;
            m *= 1 + EvalData(b.Params.ElementAtOrDefault(1), b.Src, $"버프 {b.Key} Param02") / 100;
        }
        _multiplier[target.Key] = m;
        return m;
    }

    // ---------- 장전 ----------

    /// <summary>타이머가 다 되면 +1, 아직 최대보다 적으면 이어서 다시 시작</summary>
    private void RechargeTick()
    {
        foreach (var r in _recharges)
        {
            if (r.TimerEnd != _t) continue;
            var now = _vars[r.Var].AsNumber + 1;
            Set(r.Var, RtValue.Of(now), r.Src);
            r.TimerEnd = now < r.Max ? _t + r.Period : null;
        }
    }

    /// <summary>스택이 최대보다 적어진 순간 타이머 시작. 도는 중에 더 줄어도 초기화하지 않음</summary>
    private void RechargeStart()
    {
        foreach (var r in _recharges)
            if (r.TimerEnd is null && _vars[r.Var].AsNumber < r.Max) r.TimerEnd = _t + r.Period;
    }

    // ---------- 입력 ----------

    private void RegisterPresses()
    {
        foreach (var p in _presses)
            if (p.Time == _t) p.Pending = true;
    }

    private void Consume(BranchNode br)
    {
        foreach (var cmd in _ev.PressCommands(br.Condition))
        {
            var p = _presses.FirstOrDefault(p => p.Pending && p.E.Command == cmd);
            if (p is null) continue;
            p.Pending = false;
            p.Done = true;
            _r.Inputs.Add(new InputUse(p.Time, cmd, InputResult.Used, _t, p.E.Src, br.Src, p.E.IsEvent));
        }
    }

    // ---------- 브랜치 ----------

    /// <summary>파일 순서대로, 처음 참이 되는 브랜치를 탐. 액션 맨 위의 Func 참조(강제 착지 등)는 항상 열려 있음, 블록은 StartTime~EndTime 동안만</summary>
    private void EvaluateBranches(int lt)
    {
        var a = _cur!;
        var list = new List<BranchNode>();
        foreach (var n in a.Nodes)
        {
            switch (n)
            {
                case BranchNode br: list.Add(br); break;
                case FuncRefNode fr: Expand(fr, list, new HashSet<string>()); break;
                case BranchBlockNode bb:
                {
                    var s = Time(bb.StartTime, bb.Src, $"{bb.Element} StartTime", 0);
                    var e = bb.EndTime.Kind == TimeKind.Empty ? EndMs(a) : Time(bb.EndTime, bb.Src, $"{bb.Element} EndTime", EndMs(a));
                    if (s <= lt && lt <= e)
                        foreach (var item in bb.Items)
                        {
                            if (item is BranchNode b) list.Add(b);
                            else if (item is FuncRefNode f) Expand(f, list, new HashSet<string>());
                        }
                    break;
                }
            }
        }

        for (var i = 0; i < list.Count; i++)
        {
            var br = list[i];
            if (br.Condition.Trim().Length == 0) continue;
            if (!Cond(br.Condition)) continue;

            if (br.ActionIgnore) { Skip(br, "미구현 액션 (ActionIgnore)"); continue; }
            if (!_a.Actions.TryGetValue(br.ActionName, out var target)) { Skip(br, "대상 액션 없음"); continue; }
            if (target.SkillKey is int k && target.CoolTime.Trim() != "Continue"
                && _cool.TryGetValue(k, out var end) && end > _t)
            {
                Skip(br, $"스킬 {k} 쿨타임 {end - _t}ms 남음");
                continue;
            }
            Consume(br);
            Transition(target, br, i);
            return;
        }
    }

    private void Expand(FuncRefNode fr, List<BranchNode> list, HashSet<string> visiting)
    {
        if (!_a.Funcs.TryGetValue(fr.FuncName, out var f) || !visiting.Add(fr.FuncName)) return;
        foreach (var n in f.Nodes)
        {
            if (n is BranchNode b) list.Add(b);
            else if (n is FuncRefNode inner) Expand(inner, list, visiting);
        }
        visiting.Remove(fr.FuncName);
    }

    private void Skip(BranchNode br, string reason)
    {
        if (_skippedThisState.Add(br.Src)) _r.Skips.Add(new BranchSkip(_t, _cur!.Name, br.ActionName, reason, br.Src));
    }

    // ============================ 식 평가 ============================

    private bool Cond(string? condition) =>
        string.IsNullOrWhiteSpace(condition) || _ev.Eval(condition, this).IsTruthy;

    public RtValue Ident(string name)
    {
        if (_vars.TryGetValue(name, out var v)) return v;
        if (_consts.TryGetValue(name, out var c)) return c;
        if (KnownNames.IsInputCommand(name)) return RtValue.Of(_presses.Any(p => p.Pending && p.E.Command == name));
        WarnOnce("RUN002", $"ident:{name}", _cur?.Src ?? _seg.Src, $"알 수 없는 이름 {name}을(를) None으로 계산");
        return RtValue.None;
    }

    public RtValue Call(CallExpr call, Func<Expr, RtValue> eval)
    {
        switch (call.Name)
        {
            case "ActionEnd": return RtValue.Of(_t - _enter >= EndMs(_cur!));
            case "LoopCount": return RtValue.Of(_loop);
            case "CheckBuff":
            {
                var k = call.Args.Count == 1 ? eval(call.Args[0]) : RtValue.None;
                return RtValue.Of(k.Kind == RtKind.Number && HasPlayerBuff((int)k.Num));
            }
            case "keyDown":
                return RtValue.Of(call.Args.Count == 1 && call.Args[0] is IdentExpr id
                    && _presses.Any(p => p.E.Command == id.Name && p.Time <= _t && _t < p.HoldEnd));
            case "getPlayerDirection": return RtValue.Of(1);   // 방향 입력은 아직 없음 — 오른쪽 고정
            case "getCharacterMoveSpeed": return RtValue.Of(0); // 위치는 계산하지 않음
        }
        if (_skills.TryCall(call, eval, out var r)) return r;
        WarnOnce("RUN002", $"call:{call.Name}", _cur?.Src ?? _seg.Src, $"알 수 없는 함수 {call.Name}()을(를) None으로 계산");
        return RtValue.None;
    }

    private double EvalData(string? text, SourceRef src, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var v = _ev.Eval(text, _dataHost);
        if (v.IsUnknown)
        {
            WarnOnce("RUN003", $"data:{what}", src, $"{what} 식을 계산할 수 없어 0으로 계산 (\"{text}\")");
            return 0;
        }
        return v.AsNumber;
    }

    // ============================ 시간 값 ============================

    /// <summary>시간 값 → 액션 안 ms. 빈칸·형식 오류는 임시값 + RUN001 경고. Escape는 int.MinValue</summary>
    private int Time(TimeValue tv, SourceRef src, string what, int temp)
    {
        switch (tv.Kind)
        {
            case TimeKind.Ms: return tv.Ms;
            case TimeKind.ActionEnd: return EndMs(_cur!);
            case TimeKind.Escape: return int.MinValue;
            default:
                WarnOnce("RUN001", $"time:{src}:{what}", src,
                    $"{_cur?.Name} {what}{(tv.Kind == TimeKind.Invalid ? $"=\"{tv.Raw}\" 형식 오류" : " 비어 있음")} → 임시값 {temp}ms로 계산");
                return temp;
        }
    }

    /// <summary>액션의 EndTime(ms). 비어 있으면 임시값 500ms + RUN001 경고</summary>
    private int EndMs(ActionDef a)
    {
        if (a.EndTime.Kind == TimeKind.Ms) return a.EndTime.Ms;
        WarnOnce("RUN001", $"end:{a.Name}", a.Src, $"액션 {a.Name}의 EndTime이 비어 있음 → 임시값 {SegmentRunner.TempEndTimeMs}ms로 계산");
        return SegmentRunner.TempEndTimeMs;
    }

    private void WarnOnce(string code, string key, SourceRef src, string message)
    {
        if (_warned.Add(code + "|" + key)) _r.Warnings.Warn(code, src, message);
    }
}
