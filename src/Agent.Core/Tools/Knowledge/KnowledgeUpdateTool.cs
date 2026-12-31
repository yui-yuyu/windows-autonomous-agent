using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("knowledge_update",
    "共有ナレッジの分類の本文を置き換える（訂正・統合・失効用。変更前後は更新履歴に残る）。",
    KnowledgeRole.Worker, KnowledgeRole.Planner, KnowledgeRole.Front, KnowledgeRole.Curator,
    CatalogSummary = "共有ナレッジの分類の本文を置き換え",
    DefaultRoles = [KnowledgeRole.Worker, KnowledgeRole.Planner, KnowledgeRole.Front, KnowledgeRole.Curator])]
[ToolDescription(KnowledgeRole.Curator, "共有ナレッジの分類の本文を置き換える（重複統合・失効用。変更前後は更新履歴に残る）。")]
internal sealed class KnowledgeUpdateTool(
    KnowledgeStore store, KnowledgeRole writer, StepRecorder? recorder, Action<string>? onToolCalled)
{
    [Description("共有ナレッジの分類の本文を置き換える。誤りの訂正、重複の統合、古い記述の失効に使う。通常の追記には knowledge_append を使うこと。変更前後の本文は更新履歴に残り、人間が後から戻せる。")]
    public string UpdateKnowledge(
        [Description("分類の表示名または Id")] string category,
        [Description("置き換え後の本文全体（見出しやメタデータは含めない）")] string newBody,
        [Description("変更概要（任意。更新履歴に残る）")] string? summary = null)
    {
        ToolNotification.Notify(onToolCalled, "knowledge_update");
        string Core() => store.UpdateCategoryBody(category, newBody, writer, summary);
        return recorder is null
            ? Core()
            : recorder.Record("knowledge_update",
                StepRecorder.Summarize($"category={category}, newBody（{newBody.Length} 文字）"),
                Core, result => result);
    }
}
