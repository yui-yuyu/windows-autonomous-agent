using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Tools;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>ナレッジ整理役の MAF 実装。</summary>
internal sealed class CuratorRunner : ICuratorRunner
{
    private readonly MafAgentRuntime _runtime;

    internal CuratorRunner(MafAgentRuntime runtime) => _runtime = runtime;

    /// <summary>
    /// ナレッジ整理役を専用セッションで起動する（画面からの手動トリガー。Issue #25）。
    /// 全分類の本文＋目次を渡し、重複の統合・古い記述の失効・肥大した分類の分割・
    /// 矛盾の指摘を行わせる。変更はツール経由で KnowledgeStore を通り、更新履歴に
    /// 変更前後が残るため人間が後から戻せる。更新履歴自体は整理役にも渡さない
    /// （古い情報が推論に漏れ戻るのを防ぐため）。
    /// </summary>
    public async Task<KnowledgeCurationResult> CurateKnowledgeAsync(
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.CuratorKnowledgeCuration.BeginTimingScope();
        var categories = _runtime.Knowledge.ListCategories();
        var sections = new List<string>();
        foreach (var category in categories)
        {
            var body = _runtime.Knowledge.ReadCategoryBody(category.Id) ?? string.Empty;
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
        _runtime.Observer.OnKnowledgeDistributed(new KnowledgeDistributionInfo(
            KnowledgeRole.Curator,
            categories.Select(c => c.Title).ToList(),
            Unchanged: false,
            DateTimeOffset.Now));
        var prompt = $"""
            共有ナレッジの整理を行ってください。分類は {categories.Count} 件あります。
            1分類の配布上限の目安は {KnowledgeStore.MaxCategoryChars} 文字です。

            {string.Join("\n\n", sections)}
            """;
        var (text, usage) = await _runtime.RunOnceAsync(
            AgentCallKind.CuratorKnowledgeCuration, CuratorPrompts.CuratorInstructions, prompt,
            cancellationToken, _runtime.Settings.ResolvedReasoningEffortPlanner,
            KnowledgeToolBuilder.BuildForCurator(_runtime.Knowledge));
        var summary = string.IsNullOrWhiteSpace(text)
            ? "整理役の応答が空でした。変更の有無は更新履歴を確認してください。"
            : text.Trim();
        _runtime.Knowledge.RecordHistory(KnowledgeRole.Curator, "整理を実施", summary);
        return new KnowledgeCurationResult(summary, usage);
    }

    /// <summary>整理役へ1分類分を提示するときの上限（文字数）。</summary>
    private const int CuratorCategoryCapChars = 12000;
}
