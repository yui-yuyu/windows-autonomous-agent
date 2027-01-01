using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Curator;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Tools;
using Microsoft.Extensions.AI;

namespace Agent.Runners.Maf.Curator;

/// <summary>ナレッジ整理役の MAF 実装。</summary>
internal sealed class CuratorRunner : ICuratorRunner
{
    private readonly AgentSettings _settings;
    private readonly KnowledgeStore _knowledge;
    private readonly KnowledgeDistributor _distributor;
    private readonly MafOneShotRunner _oneShot;

    internal CuratorRunner(
        AgentSettings settings, KnowledgeStore knowledge,
        KnowledgeDistributor distributor, MafOneShotRunner oneShot)
    {
        _settings = settings;
        _knowledge = knowledge;
        _distributor = distributor;
        _oneShot = oneShot;
    }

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
        using var timingScope = TimingScope.Begin(AgentCallKind.CuratorKnowledgeCuration);
        var categories = _knowledge.ListCategories();
        var section = _distributor.CuratorSection(categories);
        var prompt = $"""
            共有ナレッジの整理を行ってください。分類は {categories.Count} 件あります。
            1分類の配布上限の目安は {KnowledgeStore.MaxCategoryChars} 文字です。

            {section}
            """;
        var (text, usage) = await _oneShot.RunOnceAsync(
            AgentCallKind.CuratorKnowledgeCuration, CuratorPrompts.CuratorInstructions, prompt,
            cancellationToken, _settings.ResolvedReasoningEffortPlanner,
            ToolSetFactory.Build(new ToolExecutionContext(KnowledgeRole.Curator, _knowledge)));
        var summary = string.IsNullOrWhiteSpace(text)
            ? "整理役の応答が空でした。変更の有無は更新履歴を確認してください。"
            : text.Trim();
        _knowledge.RecordHistory(KnowledgeRole.Curator, "整理を実施", summary);
        return new KnowledgeCurationResult(summary, usage);
    }
}
