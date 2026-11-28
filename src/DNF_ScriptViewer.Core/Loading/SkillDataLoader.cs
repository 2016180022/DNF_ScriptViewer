using System.Text.RegularExpressions;
using DNF_ScriptViewer.Core.Diagnostics;
using DNF_ScriptViewer.Core.Model;

namespace DNF_ScriptViewer.Core.Loading;

/// <summary>SkillData 한 줄 = 스킬 × Variant의 레벨별 수치</summary>
public sealed record SkillDataRow(int SkillKey, string Name, LevelInfoDef Info, SourceRef Src);

public sealed class SkillDataSet
{
    public string File { get; init; } = "";
    public List<SkillDataRow> Rows { get; } = new();
}

/// <summary>
/// SkillData.xml: 레벨별 수치(LevelInfo)를 한 줄 = 스킬 × Variant로 평평하게 적은 파일 (엑셀 XML 매핑으로 내보냄).
/// 열 이름: 1레벨 값은 항목 이름 그대로, 레벨당 증가량은 앞에 Grows, RowLevel 레벨의 실제 값은 앞에 Row.
/// 빈 칸(엑셀은 속성을 빼고 내보냄)과 빈 속성은 값이 없는 것으로 봄
/// </summary>
public static class SkillDataLoader
{
    private static readonly Regex ItemName = new(@"^(ConsumeMp|CoolTime|CastingTime|Value[1-9][0-9]?)$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> FixedColumns = ["SkillKey", "Name", "Variant", "OptionDesc", "MaxError", "RowLevel", "Note"];

    public static SkillDataSet? Load(string file, string text, DiagnosticBag diag)
    {
        var doc = XmlHelpers.Parse(file, text, diag);
        if (doc?.Root is null) return null;
        var data = new SkillDataSet { File = file };

        foreach (var e in doc.Root.Elements())
        {
            var src = e.Src(file);
            if (e.Name.LocalName != "Level") { diag.Warn("SD000", src, $"알 수 없는 요소 <{e.Name.LocalName}>"); continue; }
            var key = e.Int("SkillKey", file, diag, "SD000");
            if (key is null) { diag.Warn("SD000", src, "SkillKey가 없는 줄"); continue; }
            var variant = e.Str("Variant").Trim();
            if (variant.Length == 0) { diag.Warn("SD000", src, $"스킬 {key}: Variant가 없는 줄"); continue; }

            var baseVals = new Dictionary<string, string>();
            var grows = new Dictionary<string, string>();
            var row = new Dictionary<string, string>();
            foreach (var a in e.Attributes())
            {
                var name = a.Name.LocalName;
                if (a.Value.Length == 0 || FixedColumns.Contains(name)) continue;
                if (ItemName.IsMatch(name)) baseVals[name] = a.Value;
                else if (name.StartsWith("Grows", StringComparison.Ordinal) && ItemName.IsMatch(name[5..])) grows[name[5..]] = a.Value;
                else if (name.StartsWith("Row", StringComparison.Ordinal) && ItemName.IsMatch(name[3..])) row[name[3..]] = a.Value;
                else diag.Warn("SD005", src, $"스킬 {key} {variant}: 알 수 없는 열 {name}");
            }

            var rows = new Dictionary<int, IReadOnlyDictionary<string, string>>();
            var rowLevel = e.Int("RowLevel", file, diag, "SD000");
            if (rowLevel is not null)
            {
                row["Level"] = rowLevel.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                rows[rowLevel.Value] = row;
            }
            else if (row.Count > 0)
                diag.Warn("SD000", src, $"스킬 {key} {variant}: Row 값이 있는데 RowLevel이 없음 (Row 값을 쓰지 않음)");

            data.Rows.Add(new SkillDataRow(key.Value, e.Str("Name"), new LevelInfoDef(variant, baseVals, grows, rows, src), src));
        }
        return data;
    }

    /// <summary>SkillInfo의 스킬마다 SkillData 줄(SkillKey가 같은 줄, 파일 순서)을 LevelInfo로 붙임. 행 순서와 무관하게 SkillKey·Variant로 찾음</summary>
    public static void Merge(SkillInfoData skills, SkillDataSet data, DiagnosticBag diag)
    {
        var byKey = new Dictionary<int, List<LevelInfoDef>>();
        var seen = new HashSet<(int, string)>();
        foreach (var r in data.Rows)
        {
            if (!skills.Skills.TryGetValue(r.SkillKey, out var skill))
            {
                diag.Warn("SD002", r.Src, $"스킬 {r.SkillKey} {r.Info.Variant}: SkillInfo에 없는 스킬 키 (이 줄을 쓰지 않음)");
                continue;
            }
            if (!seen.Add((r.SkillKey, r.Info.Variant)))
            {
                diag.Warn("SD001", r.Src, $"스킬 {r.SkillKey} {skill.Name}: Variant=\"{r.Info.Variant}\" 줄이 또 있음 (처음 줄만 씀)");
                continue;
            }
            if (r.Name.Length > 0 && r.Name != skill.Name)
                diag.Warn("SD003", r.Src, $"스킬 {r.SkillKey}: Name \"{r.Name}\"이 SkillInfo 이름 \"{skill.Name}\"과 다름");
            if (!byKey.TryGetValue(r.SkillKey, out var list)) byKey[r.SkillKey] = list = new();
            list.Add(r.Info);
        }

        for (var i = 0; i < skills.SkillList.Count; i++)
        {
            var old = skills.SkillList[i];
            var merged = old with { LevelInfos = byKey.TryGetValue(old.Key, out var infos) ? infos : new List<LevelInfoDef>() };
            skills.SkillList[i] = merged;
            // SkillKey가 중복된 스킬(SI001)은 사전에 처음 것만 있으므로 같은 객체일 때만 바꿈
            if (skills.Skills.TryGetValue(old.Key, out var cur) && ReferenceEquals(cur, old)) skills.Skills[old.Key] = merged;
        }
    }
}
