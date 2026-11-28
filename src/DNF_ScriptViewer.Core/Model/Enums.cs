namespace DNF_ScriptViewer.Core.Model;

// 열거 값은 enum으로 정해서 사용. 데이터의 빈칸은 Unset, 모르는 값은 Unknown(원문은 Attrs에 남음)

public enum GuardType { Unset, Unknown, None, Invincible, SuperArmor }

/// <summary>작성만 하고 계산하지 않음 — 런타임은 항상 None으로 취급</summary>
public enum ActionSpeedType { Unset, Unknown, None, CastSpeed, AttackSpeed, MoveSpeed }

/// <summary>ThrowObject = 오브젝트 투척 (ImpactDelay 뒤에 오브젝트의 AttackFrame 실행)</summary>
public enum AttackType { Unset, Unknown, AttackArrow, AttackRange, RepeatAttack, ThrowObject }

public enum RangeType { Unset, Unknown, Round, Rect }

public enum BranchBlockKind { Normal, SuperCancel }

/// <summary>
/// Buff = 플레이어 지속 버프 (CheckBuff로 확인).
/// BuffRemove = BuffFrame으로 걸리는 순간, Param01의 대상(BuffKey 또는 BuffGroup(n), BuffEdit와 같은 형식) 중 걸려 있는 버프를 그 시각에 끝냄
/// </summary>
public enum BuffType { Unset, Unknown, Attack, Debuff, Buff, BuffEdit, StockRecharge, BuffRemove }

/// <summary>
/// 버프를 걸 때 같은 대상에 그룹이 겹치는 버프가 있으면: None = 검사 없이 바로 적용, Refresh = 적용하지 않음,
/// Replace = 같은 버프면 적용하지 않고 다른 버프면 교체, Stack = MaxBuffLevel까지 레벨 +1 (최대면 지속 시간만 갱신)
/// </summary>
public enum StackType { Unset, Unknown, None, Refresh, Replace, Stack }

public static class EnumParse
{
    /// <summary>빈칸 → Unset, 정의된 이름 → 그 값, 그 외 → Unknown</summary>
    public static T Parse<T>(string? raw) where T : struct, Enum
    {
        if (string.IsNullOrEmpty(raw)) return Enum.Parse<T>("Unset");
        if (raw is "Unset" or "Unknown") return Enum.Parse<T>("Unknown");
        return Enum.TryParse<T>(raw, ignoreCase: false, out var v) ? v : Enum.Parse<T>("Unknown");
    }
}
