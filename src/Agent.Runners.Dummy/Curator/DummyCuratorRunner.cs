using Agent.Core.Engine.Runners.Curator;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Runners.Dummy.Shared;

namespace Agent.Runners.Dummy.Curator;

/// <summary>ナレッジ整理役のダミー実装。</summary>
internal sealed class DummyCuratorRunner : ICuratorRunner
{
    private readonly KnowledgeStore? _knowledge;
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyCallMeasurement _measurement;

    internal DummyCuratorRunner(KnowledgeStore? knowledge, KnowledgeDistributor distributor, DummyCallMeasurement measurement)
    {
        _knowledge = knowledge;
        _distributor = distributor;
        _measurement = measurement;
    }

    /// <summary>
    /// ナレッジ整理役のダミー実装（決定的）。各分類の本文から重複行を取り除き、
    /// 変更があれば更新履歴に残る形で本文を置き換える。統合・分割・矛盾の判断は
    /// 本物の整理役（MAF）が担う。
    /// </summary>
    public Task<KnowledgeCurationResult> CurateKnowledgeAsync(CancellationToken cancellationToken)
    {
        if (_knowledge is null)
        {
            _measurement.Measure(AgentCallKind.CuratorKnowledgeCuration);
            return Task.FromResult(new KnowledgeCurationResult(
                "（ダミー整理）共有ナレッジのストアが無いため、整理は行われませんでした。",
                TokenUsage.Zero));
        }
        var categories = _knowledge.ListCategories();
        var section = _distributor.CuratorSection(categories);
        _measurement.Measure(AgentCallKind.CuratorKnowledgeCuration, knowledgeChars: section.Length);
        var changed = new List<string>();
        foreach (var category in categories)
        {
            var body = _knowledge.ReadCategoryBody(category.Id) ?? string.Empty;
            var seen = new HashSet<string>();
            var kept = new List<string>();
            foreach (var line in body.ReplaceLineEndings("\n").Split('\n'))
            {
                var key = line.Trim();
                if (key.Length > 0 && !seen.Add(key))
                {
                    continue;
                }
                kept.Add(line);
            }
            var deduped = string.Join("\n", kept).Trim();
            if (deduped != body.Trim())
            {
                _knowledge.UpdateCategoryBody(
                    category.Id, deduped, KnowledgeRole.Curator,
                    "（ダミー整理）重複行を除去");
                changed.Add(category.Title);
            }
        }
        var summary = changed.Count == 0
            ? $"（ダミー整理）分類 {categories.Count} 件を確認し、重複行は見つかりませんでした。変更なし。"
            : $"（ダミー整理）分類 {categories.Count} 件を確認し、" +
              $"{string.Join("、", changed)} の重複行を除去しました（変更前後は更新履歴に記録済み）。";
        _knowledge.RecordHistory(KnowledgeRole.Curator, "整理を実施（ダミー）", summary);
        return Task.FromResult(new KnowledgeCurationResult(summary, TokenUsage.Zero));
    }
}
