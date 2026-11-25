using DNF_ScriptViewer.Core.Diagnostics;
using DNF_ScriptViewer.Core.Expressions;
using DNF_ScriptViewer.Core.Loading;
using DNF_ScriptViewer.Core.Model;

namespace DNF_ScriptViewer.Core.Runtime;

/// <summary>시각 t에서 브랜치 한 줄의 판정</summary>
public enum ProbeStatus
{
    /// <summary>조건 만족 — 이 틱에 탈 수 있음</summary>
    True,
    False,
    /// <summary>조건을 계산할 수 없음 (Unknown) — 런타임은 불만족으로 봄</summary>
    Unknown,
    /// <summary>조건이 비어 있어 런타임이 건너뜀</summary>
    Empty,
    /// <summary>조건은 만족하지만 ActionIgnore (미구현 액션)</summary>
    NotImplemented,
    /// <summary>조건은 만족하지만 대상 액션이 없음</summary>
    NoTarget,
    /// <summary>조건은 만족하지만 대상 스킬이 쿨타임</summary>
    CoolTime,
}

/// <summary>
/// 조건 글자의 한 조각. Atom이면 &amp;&amp;·|| 로 나뉜 조건 하나이고 Value는 그 조건의 지금 값 (식을 못 읽으면 null).
/// Atom이 아니면 연산자·괄호·공백
/// </summary>
public sealed record CondPart(string Text, bool Atom, RtValue? Value);

/// <summary>
/// 브랜치 한 줄. Index = 평가 순서(파일 순서, Func 펼침) 안의 순번. 블록의 StartTime~EndTime 창은 판정에 쓰지 않음
/// (사용자는 액션이 끝나는 순간을 모르고 보므로, 모든 브랜치의 조건을 지금 값으로 보여 줌 — 런타임은 창 안에서만 탐).
/// Via = 이 브랜치를 펼쳐 온 Func 이름들 (바깥 → 안), ViaRef = 펼쳐 온 액션 안의 Func 참조 줄 (펼친 것이 아니면 null),
/// Block = 들어 있는 블록 (액션 맨 위면 null), Taken = 이 액션을 나갈 브랜치 (브랜치 예정),
/// Parts = 조건을 조각낸 것과 조각별 값
/// </summary>
public sealed record ProbeRow(int Index, BranchNode Branch, IReadOnlyList<string> Via, FuncRefNode? ViaRef, BranchBlockNode? Block,
    ProbeStatus Status, RtValue Value, int? CoolRemainMs, bool Ignored, bool Taken, IReadOnlyList<CondPart> Parts);

/// <summary>
/// 시각 t의 현재 액션과 그 브랜치 판정 결과.
/// Exit = 이 액션을 나간 전이 (구간 끝까지 머물면 null), OpenBlocks = 창이 열린 블록,
/// ExecutedLines = 현재 액션에 들어온 뒤 t까지 실행 기록이 남은 ActionScript 줄
/// (변수 변화·타격·버프·건너뛴 브랜치, 그리고 기록이 남은 BuffFrame을 품은 AttackFrame),
/// NextInputs·NextInputTime = 판정에 미리 넣은 다음 입력 (t 뒤에 처음 등록되는 눌림, 같은 시각이면 모두)
/// </summary>
public sealed record ProbeResult(StateSpan Span, ActionDef Action, int LocalMs, int EndMs,
    IReadOnlyList<ProbeRow> Rows, Transition? Exit,
    IReadOnlySet<BranchBlockNode> OpenBlocks, IReadOnlySet<int> ExecutedLines,
    IReadOnlyList<string> NextInputs, int? NextInputTime);

/// <summary>
/// 재생 시점 조건 재평가. 선계산 결과(SegmentResult)에서 시각 t의 상태·변수·입력·쿨타임·버프를 되살려,
/// 런타임과 같은 규칙(파일 순서, 맨 위 Func 참조는 항상 열림, 블록은 StartTime~EndTime)으로 현재 액션의 브랜치를 다시 평가.
/// 런타임 계산은 바꾸지 않음 — 뷰어 표시용
/// </summary>
public static class BranchProbe
{
    public static ProbeResult? Probe(DataSet set, SegmentDef seg, SegmentResult r, InputSequence? input, int t)
    {
        var a = set.ActionScript;
        var span = r.StateAt(t);
        if (a is null || span is null || !a.Actions.TryGetValue(span.State, out var action)) return null;

        var host = new Host(set, seg, r, input, span, action, t);
        var lt = t - span.Start;
        var endMs = host.EndMs(action);

        // 이 액션을 나간 전이: 상태 구간 끝에서 이 상태로부터 나간 것
        var exit = r.Transitions.FirstOrDefault(x => x.Time == span.End && x.From == span.State);
        // 다른 브랜치가 모두 불만족이라 EndTime에 나간 경우: 나간 브랜치의 ActionEnd()는 만족으로 표시
        var exitAtEnd = exit is not null && exit.Time - span.Start >= endMs;

        var rows = new List<ProbeRow>();
        var open = new HashSet<BranchBlockNode>();
        var index = 0;
        var takenMarked = false;
        FuncRefNode? curRef = null; // 지금 펼치는 액션 안의 Func 참조

        void Add(BranchNode br, List<string> via, BranchBlockNode? block)
        {
            var viaRef = via.Count > 0 ? curRef : null;
            var taken = !takenMarked && exit is not null && exit.Src == br.Src;
            if (taken) takenMarked = true;
            int? cool = null;
            if (a.Actions.TryGetValue(br.ActionName, out var target) && target.SkillKey is int k && target.CoolTime.Trim() != "Continue")
                cool = host.CoolRemain(k);

            // 창(StartTime~EndTime) 안·밖은 판정에 쓰지 않음: 사용자가 액션 끝 시각을 모르는 채로 보므로 모든 브랜치의 조건을 지금 값으로 보여 줌
            var i = index++;
            if (br.Condition.Trim().Length == 0)
            {
                rows.Add(new ProbeRow(i, br, via.ToArray(), viaRef, block, ProbeStatus.Empty, RtValue.None, cool,
                    br.ActionIgnore, taken, Array.Empty<CondPart>()));
                return;
            }
            host.ForceActionEnd = taken && exitAtEnd;
            var v = host.Eval(br.Condition);
            var parts = Parts(br.Condition, host);
            host.ForceActionEnd = false;
            var status = v.IsUnknown ? ProbeStatus.Unknown
                : !v.IsTruthy ? ProbeStatus.False
                : br.ActionIgnore ? ProbeStatus.NotImplemented
                : target is null ? ProbeStatus.NoTarget
                : cool is > 0 ? ProbeStatus.CoolTime
                : ProbeStatus.True;
            rows.Add(new ProbeRow(i, br, via.ToArray(), viaRef, block, status, v, cool, br.ActionIgnore, taken, parts));
        }

        void Expand(FuncRefNode fr, List<string> via, BranchBlockNode? block)
        {
            if (!a.Funcs.TryGetValue(fr.FuncName, out var f) || via.Contains(fr.FuncName)) return;
            via.Add(fr.FuncName);
            foreach (var n in f.Nodes)
            {
                if (n is BranchNode b) Add(b, via, block);
                else if (n is FuncRefNode inner) Expand(inner, via, block);
            }
            via.RemoveAt(via.Count - 1);
        }

        foreach (var n in action.Nodes)
        {
            switch (n)
            {
                case BranchNode br: Add(br, new List<string>(), null); break;
                case FuncRefNode fr: curRef = fr; Expand(fr, new List<string>(), null); break;
                case BranchBlockNode bb:
                {
                    // 열린 블록은 스크립트 탭 배경 표시에만 씀 (판정에는 쓰지 않음)
                    var s = host.Time(bb.StartTime, 0);
                    var e = bb.EndTime.Kind == TimeKind.Empty ? endMs : host.Time(bb.EndTime, endMs);
                    if (s <= lt && lt <= e) open.Add(bb);
                    foreach (var item in bb.Items)
                    {
                        if (item is BranchNode b) Add(b, new List<string>(), bb);
                        else if (item is FuncRefNode f) { curRef = f; Expand(f, new List<string>(), bb); }
                    }
                    break;
                }
            }
        }

        // 실행 기록이 남은 줄: 이 상태 구간 안, t까지
        var file = a.File.Length > 0 ? a.File : DataLoader.ActionScriptFile;
        var until = Math.Min(t, span.End);
        var lines = new HashSet<int>();
        void Mark(int time, SourceRef src)
        {
            if (time >= span.Start && time <= until && src.File == file && src.Line > 0) lines.Add(src.Line);
        }
        foreach (var x in r.Vars) Mark(x.Time, x.Src);
        foreach (var x in r.Skips) Mark(x.Time, x.Src);
        // 타격·버프는 발동시킨 액션 구간에 묶음 (BuffIndex 지연으로 액션이 끝난 뒤 들어가도 그 액션의 줄로).
        // 오브젝트가 낸 것은 던진 줄(ThrowObject AttackFrame)로 — 오브젝트 정의 줄은 액션 밖이라 표시하지 않음
        var owners = Owners(a);
        void MarkOwned(int time, SourceRef owner)
        {
            if (time <= t && OwnerSpan(r, owners, owner, time) == span) lines.Add(owner.Line);
        }
        foreach (var x in r.Hits) MarkOwned(x.Time, x.OwnerSrc);
        foreach (var x in r.Buffs) MarkOwned(x.Start, x.OwnerSrc);
        foreach (var x in r.Objects) MarkOwned(x.Start, x.Src);

        // 기록이 남은 BuffFrame(일부만 발동해도)을 품은 AttackFrame도 실행 표시 (중첩이면 바깥까지)
        bool MarkFrames(IEnumerable<ScriptNode> nodes)
        {
            var any = false;
            foreach (var n in nodes)
            {
                if (n is AttackFrameNode af)
                {
                    if (MarkFrames(af.Children) || lines.Contains(af.Src.Line)) { lines.Add(af.Src.Line); any = true; }
                }
                else if (lines.Contains(n.Src.Line)) any = true;
            }
            return any;
        }
        MarkFrames(action.Nodes);

        return new ProbeResult(span, action, lt, endMs, rows, exit, open, lines, host.NextInputs, host.NextInputTime);
    }

    /// <summary>
    /// ActionScript 줄 → 그 줄을 품은 액션 이름 (AttackFrame 안쪽까지). 타격·버프 기록(SourceRef = BuffFrame 줄)을
    /// 시각이 아니라 발동시킨 액션에 묶을 때 씀 (BuffIndex 지연으로 액션이 끝난 뒤 들어간 타격도 그 액션 것으로)
    /// </summary>
    public static IReadOnlyDictionary<int, string> Owners(ActionScriptData a)
    {
        lock (_ownersCache)
        {
            if (!_ownersCache.TryGetValue(a, out var map)) _ownersCache.Add(a, map = LineOwners(a));
            return map;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ActionScriptData, Dictionary<int, string>> _ownersCache = new();

    /// <summary>
    /// 타격·버프 기록을 발동시킨 액션 구간: 기록의 줄(BuffFrame)을 품은 액션의, 기록 시각 이전에 마지막으로 들어간 구간.
    /// ActionScript 밖의 줄(장전 등)이면 null
    /// </summary>
    public static StateSpan? OwnerSpan(SegmentResult r, IReadOnlyDictionary<int, string> owners, SourceRef src, int time)
    {
        if (src.File != DataLoader.ActionScriptFile || !owners.TryGetValue(src.Line, out var name)) return null;
        StateSpan? found = null;
        foreach (var s in r.States)
        {
            if (s.Start > time) break;
            if (s.State == name) found = s;
        }
        return found;
    }

    /// <summary>
    /// 애니 반복 재진입: 같은 액션으로 다시 들어간 전이 중, 조건이 ActionEnd()뿐인 안전장치 브랜치로 들어간 것
    /// (애니가 끝났는데 갈 곳이 없어 다시 돈 것 — 같은 액션이 이어진 것으로 봄). 그 밖의 조건(입력·회차·변수)으로 다시 들어가면 의도한 루프
    /// </summary>
    public static bool IsRepeat(Transition x) =>
        x.From == x.To && x.Condition.Replace(" ", "") == "ActionEnd()";

    /// <summary>
    /// 상태 구간을 "회차"로 묶음: 애니 반복 재진입(IsRepeat)으로 이어진 구간은 한 회차. 의도한 루프 재진입·다른 액션 전이는 새 회차.
    /// 결과는 시각 순 (캐시)
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<StateSpan>> Rounds(SegmentResult r)
    {
        lock (_roundsCache)
        {
            if (_roundsCache.TryGetValue(r, out var cached)) return cached;
            var rounds = new List<IReadOnlyList<StateSpan>>();
            List<StateSpan>? cur = null;
            foreach (var s in r.States)
            {
                var repeat = cur is not null && cur[^1].State == s.State
                    && r.Transitions.Any(x => x.Time == s.Start && x.From == s.State && x.To == s.State && IsRepeat(x));
                if (repeat) cur!.Add(s);
                else rounds.Add(cur = new List<StateSpan> { s });
            }
            _roundsCache.Add(r, rounds);
            return rounds;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SegmentResult, List<IReadOnlyList<StateSpan>>> _roundsCache = new();

    /// <summary>구간이 속한 회차</summary>
    public static IReadOnlyList<StateSpan> RoundOf(SegmentResult r, StateSpan span) =>
        Rounds(r).FirstOrDefault(g => g.Contains(span)) ?? new[] { span };

    private static Dictionary<int, string> LineOwners(ActionScriptData a)
    {
        var map = new Dictionary<int, string>();
        void Walk(IEnumerable<ScriptNode> nodes, string owner)
        {
            foreach (var n in nodes)
            {
                map.TryAdd(n.Src.Line, owner);
                if (n is AttackFrameNode af) Walk(af.Children, owner);
            }
        }
        foreach (var act in a.ActionList) Walk(act.Nodes, act.Name);
        return map;
    }

    /// <summary>조건을 &amp;&amp;·|| 로 나눈 조각과 조각별 값. host가 null이면 값 없이 조각만</summary>
    private static List<CondPart> Parts(string condition, Host? host)
    {
        var list = new List<CondPart>();
        foreach (var (text, atom) in SplitCondition(condition))
        {
            RtValue? v = null;
            if (atom && host is not null)
            {
                var r = host.Eval(text);
                v = r.IsUnknown && !host.CanParse(text) ? null : r;
            }
            list.Add(new CondPart(text, atom, v));
        }
        return list;
    }

    /// <summary>
    /// 조건 글자를 조각냄: 조건 하나(Atom) / 연결 글자(&amp;&amp;, ||, 바깥 괄호, 공백).
    /// 함수 호출 괄호와 !(...) 같이 조건 안쪽의 괄호는 조건에 포함. 글자를 모두 이어 붙이면 원래 조건과 같음
    /// </summary>
    public static List<(string Text, bool Atom)> SplitCondition(string s)
    {
        var parts = new List<(string, bool)>();
        var glue = new System.Text.StringBuilder();
        var i = 0;
        void FlushGlue()
        {
            if (glue.Length > 0) { parts.Add((glue.ToString(), false)); glue.Clear(); }
        }
        bool IsOp(int p) => p + 1 < s.Length && ((s[p] == '&' && s[p + 1] == '&') || (s[p] == '|' && s[p + 1] == '|'));

        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c) || c is '(' or ')') { glue.Append(c); i++; continue; }
            if (IsOp(i)) { glue.Append(s, i, 2); i += 2; continue; }

            // 조건 하나: 이 깊이에서 &&·|| 또는 짝 없는 ')'가 나올 때까지
            var start = i;
            var depth = 0;
            while (i < s.Length)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')') { if (depth == 0) break; depth--; }
                else if (depth == 0 && IsOp(i)) break;
                i++;
            }
            var end = i;
            while (end > start && char.IsWhiteSpace(s[end - 1])) end--;
            FlushGlue();
            parts.Add((s[start..end], true));
            glue.Append(s, end, i - end);
        }
        FlushGlue();
        return parts;
    }

    /// <summary>시각 t의 값을 되살린 식 평가 호스트 (런타임 Sim의 Ident·Call과 같은 규칙)</summary>
    private sealed class Host : IEvalHost
    {
        private readonly ExprEvaluator _ev = new();
        private readonly Dictionary<string, RtValue> _vars;
        private readonly Dictionary<string, RtValue> _consts = new();
        private readonly SegmentResult _r;
        private readonly StateSpan _span;
        private readonly ActionDef _action;
        private readonly SkillContext _skills;
        private readonly int _t;
        private readonly HashSet<string> _pending = new();
        private readonly List<(string Cmd, int Start, int End)> _holds = new();

        public IReadOnlyList<string> NextInputs { get; } = Array.Empty<string>();
        public int? NextInputTime { get; }

        /// <summary>켜면 ActionEnd()를 만족으로 계산 (EndTime에 나간 브랜치 표시용)</summary>
        public bool ForceActionEnd { get; set; }

        public Host(DataSet set, SegmentDef seg, SegmentResult r, InputSequence? input, StateSpan span, ActionDef action, int t)
        {
            _r = r;
            _span = span;
            _action = action;
            _t = t;
            _vars = r.VarsAt(t);
            _skills = new SkillContext(set.SkillInfo, set.Segments, seg);
            foreach (var c in set.ActionScript!.Constants)
                _consts[c.Name] = RtValue.ParseLiteral(c.Value) ?? RtValue.Of(0);

            // 아직 쓰지 않은 눌림: 등록 시각 ≤ t < 쓰거나 버린 시각
            foreach (var u in r.Inputs)
                if (u.PressTime <= t && (u.ResultTime is null || u.ResultTime > t)) _pending.Add(u.Command);
            // 다음 입력: t 뒤에 처음 등록되는 눌림(같은 시각이면 모두)도 눌린 것으로 판정 — 다음에 어느 브랜치로 갈지 미리 보이게.
            // 단 그 눌림을 처음 평가하는 액션(= 그 입력으로 브랜치하기 직전 액션)의 회차에서만. 그 앞의 액션들에는 넣지 않음.
            // 등록된 틱에 바로 브랜치하면 그 틱부터 새 상태이므로, 등록 1ms 전의 상태가 처음 평가한 액션.
            // 회차 = 애니 반복 재진입(ActionEnd()만으로 자기 자신)으로 이어진 구간 전체 — 예: 500ms마다 다시 도는 Idle 전체
            var next = r.Inputs.Where(u => u.PressTime > t).Select(u => u.PressTime).DefaultIfEmpty(int.MaxValue).Min();
            if (next != int.MaxValue && r.StateAt(Math.Max(0, next - 1)) is { } at && BranchProbe.RoundOf(r, span).Contains(at))
            {
                NextInputTime = next;
                NextInputs = r.Inputs.Where(u => u.PressTime == next).Select(u => u.Command).Distinct().ToList();
                foreach (var c in NextInputs) _pending.Add(c);
            }
            // 누르고 있는 키: 녹화 시각 + 입력 지연부터 Hold 동안
            if (input is not null)
                foreach (var e in input.Inputs.Where(e => e.Time is >= 0 && !e.IsEvent))
                {
                    var s = e.Time!.Value + r.InputDelay;
                    _holds.Add((e.Command, s, s + (e.Hold ?? 0)));
                }
        }

        public RtValue Eval(string text) => _ev.Eval(text, this);

        public bool CanParse(string text) => _ev.Parse(text) is not null;

        public int? CoolRemain(int skillKey)
        {
            int? best = null;
            foreach (var c in _r.CoolTimes)
                if (c.SkillKey == skillKey && c.Start <= _t && _t < c.End) best = Math.Max(best ?? 0, c.End - _t);
            return best;
        }

        public int EndMs(ActionDef a) => a.EndTime.Kind == TimeKind.Ms ? a.EndTime.Ms : SegmentRunner.TempEndTimeMs;

        public int Time(TimeValue tv, int temp) => tv.Kind switch
        {
            TimeKind.Ms => tv.Ms,
            TimeKind.ActionEnd => EndMs(_action),
            TimeKind.Escape => int.MinValue,
            _ => temp,
        };

        public RtValue Ident(string name)
        {
            if (_vars.TryGetValue(name, out var v)) return v;
            if (_consts.TryGetValue(name, out var c)) return c;
            if (KnownNames.IsInputCommand(name)) return RtValue.Of(_pending.Contains(name));
            return RtValue.None;
        }

        public RtValue Call(CallExpr call, Func<Expr, RtValue> eval)
        {
            switch (call.Name)
            {
                case "ActionEnd": return RtValue.Of(ForceActionEnd || _t - _span.Start >= EndMs(_action));
                case "LoopCount": return RtValue.Of(_span.LoopCount);
                case "CheckBuff":
                {
                    var k = call.Args.Count == 1 ? eval(call.Args[0]) : RtValue.None;
                    return RtValue.Of(k.Kind == RtKind.Number && _r.Buffs.Any(b =>
                        b.Target == BuffTarget.Player && b.BuffKey == (int)k.Num && b.Start <= _t && (b.End is null || b.End > _t)));
                }
                case "keyDown":
                    return RtValue.Of(call.Args.Count == 1 && call.Args[0] is IdentExpr id
                        && _holds.Any(h => h.Cmd == id.Name && h.Start <= _t && _t < h.End));
                case "getPlayerDirection": return RtValue.Of(1);
                case "getCharacterMoveSpeed": return RtValue.Of(0);
            }
            return _skills.TryCall(call, eval, out var r) ? r : RtValue.None;
        }
    }
}
