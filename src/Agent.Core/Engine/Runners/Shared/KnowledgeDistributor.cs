using Agent.Core.Engine.Diagnostics;
using Agent.Core.Knowledge;

namespace Agent.Core.Engine.Runners.Shared;

/// <summary>配布内容を決め、プロンプト準備時に通知する。単発呼び出しには状態を渡さない。</summary>
internal sealed class KnowledgeDistributor(KnowledgeStore? knowledge, IAgentCallObserver observer)
{
    internal string KnowledgeSectionFor(
        KnowledgeRole role, KnowledgeDistributionState? state = null, int? goalVersion = null)
    {
        if (knowledge is null)
        {
            return string.Empty;
        }
        // 窓口は目次だけを渡し、必要な本文は knowledge_read で取得する。
        var indexOnly = role == KnowledgeRole.Front;
        KnowledgeDistribution distribution;
        try
        {
            distribution = knowledge.BuildDistribution(role, includeIndex: indexOnly, indexOnly: indexOnly);
        }
        catch (Exception ex)
        {
            observer.OnDiagnosticLog($"共有ナレッジの読み込みに失敗したため、配布なしで続行します: {ex.Message}");
            return string.Empty;
        }
        if (distribution.CategoryTitles.Count == 0 && !indexOnly)
        {
            return string.Empty;
        }
        var unchanged = state?.Prepare(goalVersion, distribution.ContentHash) == true;
        observer.OnKnowledgeDistributed(new KnowledgeDistributionInfo(
            role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
        if (!unchanged)
        {
            TimingScope.AddPart("共有ナレッジ", distribution.Section.Length);
            return distribution.Section;
        }
        var titles = distribution.CategoryTitles.Count == 0
            ? "（本文のある分類なし）"
            : string.Join("、", distribution.CategoryTitles);
        var unchangedNote = $"【共有ナレッジ】前回配布から変更なし（分類: {titles}）。" +
                            "文脈内の前回配布分を参照してください。";
        TimingScope.AddPart("共有ナレッジ", unchangedNote.Length);
        return unchangedNote;
    }

    /// <summary>プロンプト本文へ共有ナレッジの節を添える（節が空なら本文のまま）。</summary>
    internal static string WithKnowledge(string body, string knowledgeSection) =>
        string.IsNullOrWhiteSpace(knowledgeSection)
            ? body
            : body + "\n\n" + knowledgeSection;

    /// <summary>整理役へ1分類分を提示するときの上限（文字数）。</summary>
    private const int CuratorCategoryCapChars = 12000;

    internal string CuratorSection(IReadOnlyList<KnowledgeCategoryInfo> categories)
    {
        if (knowledge is null)
        {
            return string.Empty;
        }
        var sections = new List<string>();
        foreach (var category in categories)
        {
            var body = knowledge.ReadCategoryBody(category.Id) ?? string.Empty;
            var truncated = body.Length > CuratorCategoryCapChars;
            var bodyText = truncated ? body[..CuratorCategoryCapChars] : body;
            sections.Add(
                $"### {category.Title}（{category.Id}）" +
                $"［配布先: {string.Join("/", category.Roles.Select(KnowledgeRoles.Label))}］" +
                $"更新 {category.UpdatedAt:yyyy/MM/dd}／{category.CharCount} 文字\n" +
                (bodyText.Length == 0 ? "（本文なし）" : bodyText) +
                (truncated
                    ? $"\n…（長いため先頭 {CuratorCategoryCapChars} 文字のみ提示。" +
                      "この分類は全文が見えていないため、knowledge_update による全文置換はしないでください）"
                    : string.Empty));
        }
        observer.OnKnowledgeDistributed(new KnowledgeDistributionInfo(
            KnowledgeRole.Curator,
            categories.Select(c => c.Title).ToList(),
            Unchanged: false,
            DateTimeOffset.Now));
        return string.Join("\n\n", sections);
    }
}
