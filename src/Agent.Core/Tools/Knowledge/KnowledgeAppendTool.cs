using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("knowledge_append",
    "共有ナレッジの分類（環境／人間関係・上司／共通教訓／手続きの知恵）へ追記する。会話で得た人間関係・上司の情報や環境について分かったことはここへ残すこと。推測は「推測:」と分かる書き方にし、出どころは本文に書かない（更新履歴に自動記録される）。",
    KnowledgeRole.Worker, KnowledgeRole.Planner, KnowledgeRole.Front, KnowledgeRole.Curator,
    CatalogSummary = "共有ナレッジに追記",
    DefaultRoles = [KnowledgeRole.Worker, KnowledgeRole.Planner, KnowledgeRole.Front, KnowledgeRole.Curator])]
[ToolDescription(KnowledgeRole.Curator, "共有ナレッジの分類へ内容を追記する。")]
internal sealed class KnowledgeAppendTool(
    KnowledgeStore store, KnowledgeRole writer, StepRecorder? recorder, Action<string>? onToolCalled)
{
    [Description("共有ナレッジの分類へ内容を追記する。気付いた環境の事実、一般化できる教訓、会話で得た人間関係の情報などを残すときに使う。分類は表示名（環境／人間関係・上司／共通教訓／手続きの知恵）か Id で指定する。推測は「推測:」と分かる書き方にすること。出どころは本文に書かない（更新履歴に自動で記録される）。")]
    public string AppendKnowledge(
        [Description("分類の表示名または Id")] string category,
        [Description("追記する内容（Markdown の箇条書きなど、短く具体的に）")] string content,
        [Description("変更概要（任意。更新履歴に残る）")] string? summary = null)
    {
        ToolNotification.Notify(onToolCalled, "knowledge_append");
        string Core() => store.AppendKnowledge(category, content, writer, summary);
        return recorder is null
            ? Core()
            : recorder.Record("knowledge_append",
                StepRecorder.Summarize($"category={category}, content: {content}"),
                Core, result => result);
    }
}
