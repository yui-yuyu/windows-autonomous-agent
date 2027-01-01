using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Curator;

/// <summary>
/// ナレッジ整理役の実行結果。Summary は実施内容の要約（統合・失効・分割・矛盾指摘）。
/// 変更の実体は KnowledgeStore 経由で更新履歴に記録される。
/// </summary>
public sealed record KnowledgeCurationResult(
    string Summary,
    TokenUsage Usage);

/// <summary>ナレッジ整理役の境界（Issue #53）。</summary>
public interface ICuratorRunner
{
    /// <summary>
    /// ナレッジ整理役を起動し、全ナレッジ＋目次を読んで重複の統合・古い記述の失効・
    /// 肥大した分類の分割・矛盾の指摘を行う。変更は更新履歴に記録され、
    /// 人間が後から戻せる。v1 は画面からの手動トリガーのみ（定期実行はしない）。
    /// </summary>
    Task<KnowledgeCurationResult> CurateKnowledgeAsync(CancellationToken cancellationToken)
        => Task.FromResult(new KnowledgeCurationResult(
            "この実装ではナレッジ整理は行われません。", TokenUsage.Zero));
}
