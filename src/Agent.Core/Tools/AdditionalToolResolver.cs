using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

internal sealed record AdditionalToolResolution(
    IReadOnlyList<string> AcceptedIds,
    IReadOnlyDictionary<string, string> Rejections);

internal static class AdditionalToolResolver
{
    /// <summary>
    /// declaredIds はスキルなしなら null。requestedIds が null の旧ゴールだけは
    /// スキル宣言全体を候補にし、既定の file は読み飛ばす。採用IDは台帳表記で返す。
    /// </summary>
    public static AdditionalToolResolution Resolve(
        IReadOnlyCollection<string>? requestedIds, IReadOnlyCollection<string>? declaredIds,
        KnowledgeRole role, ToolSetup? setup)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var accepted = new List<string>();
        var rejected = new Dictionary<string, string>(comparer);
        var candidates = requestedIds ?? declaredIds ?? [];
        foreach (var id in candidates.Select(id => id ?? string.Empty).Distinct(comparer))
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                rejected[id] = "追加ツールIDが空です。";
            }
            else if (declaredIds is null)
            {
                rejected[id] = $"スキルなしではツール '{id}' を追加できません。";
            }
            else if (comparer.Equals(id, CliToolDescriptors.FileToolId))
            {
                if (requestedIds is not null)
                {
                    rejected[id] = $"'{id}' は既定ツールのため追加指定できません。";
                }
            }
            else if (!declaredIds.Contains(id, comparer))
            {
                rejected[id] = $"ツール '{id}' はスキルに宣言されていません。";
            }
            else if (!CliToolDescriptors.AllowedRoles.Contains(role))
            {
                rejected[id] = $"ツール '{id}' は役割 {role} では使用できません。";
            }
            else if (setup is null || !setup.Registry.TryGet(id, out var def))
            {
                rejected[id] = $"ツール '{id}' は台帳に登録されていないため使用できません。";
            }
            else if (!setup.IsUsable(id))
            {
                var status = setup.GetStatus(id);
                rejected[id] = $"ツール '{id}' は検証NG（{status.Status}: {status.Detail}）のため使用できません。"
                    + (requestedIds is null ? "このツールが必要な形式はスキップ扱いにしてください。" : string.Empty);
            }
            else
            {
                accepted.Add(def.Id);
            }
        }
        return new(accepted, rejected);
    }
}
