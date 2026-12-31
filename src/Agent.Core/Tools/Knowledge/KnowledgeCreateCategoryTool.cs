using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("knowledge_create_category",
    "共有ナレッジに新しい分類を作る（肥大した分類の分割用）。",
    KnowledgeRole.Curator,
    DefaultRoles = [KnowledgeRole.Curator])]
internal sealed class KnowledgeCreateCategoryTool(KnowledgeStore store, KnowledgeRole writer)
{
    [Description("共有ナレッジに新しい分類を作る（整理役の分割や、新しいジャンルの追加用）。Id は英小文字・数字・-・_ で指定する。roles は配布先をカンマ区切りで指定する（planner, worker, verifier, front）。検証者へ渡してよいのは環境の事実だけ。")]
    public string CreateKnowledgeCategory(
        [Description("分類 Id（英小文字・数字・-・_）")] string id,
        [Description("分類の表示名")] string title,
        [Description("1行要約（目次に載る）")] string summary,
        [Description("配布先の役割（カンマ区切り: planner, worker, verifier, front）")] string roles,
        [Description("分類の本文")] string body)
    {
        var parsedRoles = (roles ?? string.Empty)
            .Split(new[] { ',', '、', '/', ' ' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => KnowledgeRoles.TryParse(token, out var role) ? role : (KnowledgeRole?)null)
            .Where(r => r is not null)
            .Select(r => r!.Value)
            .Distinct()
            .ToList();
        return store.CreateCategory(id, title, summary, parsedRoles, body, writer);
    }
}
