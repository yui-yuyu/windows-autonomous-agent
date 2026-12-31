using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("knowledge_read",
    "共有ナレッジの分類の本文を読む（読み取り専用）。毎ターン渡されるのは目次だけなので、内容が必要なときは分類名を指定して読むこと。",
    KnowledgeRole.Front, KnowledgeRole.Curator,
    DefaultRoles = [KnowledgeRole.Front, KnowledgeRole.Curator])]
[ToolDescription(KnowledgeRole.Curator, "共有ナレッジの分類の本文を読む。")]
internal sealed class KnowledgeReadTool(KnowledgeStore store, Action<string>? onToolCalled)
{
    private const int MaxReadChars = 20000;

    [Description("共有ナレッジの分類の本文を読む。目次だけが渡されている場合に、内容が必要な分類を指定して読む。")]
    public string ReadKnowledge(
        [Description("分類の表示名または Id")] string category)
    {
        ToolNotification.Notify(onToolCalled, "knowledge_read");
        var body = store.ReadCategoryBody(category);
        if (body is null)
        {
            return $"分類 '{category}' が見つかりません。";
        }
        return body.Length <= MaxReadChars
            ? body
            : body[..MaxReadChars] +
              $"\n…（長いため先頭 {MaxReadChars} 文字で切りました。全文置換はしないでください）";
    }
}
