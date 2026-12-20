using System.ComponentModel;
using Agent.Core.Knowledge;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// 共有ナレッジの読み書きを MAF のツール関数として公開するホスト（Issue #25）。
/// 書き手の役割を固定して持ち、書き込みはすべて KnowledgeStore 経由で
/// 更新履歴（人間用。AI の文脈には読み込まれない）に記録される。
/// 出どころはナレッジ本文には書かない。
/// ワーカー用に StepRecorder を渡すと、呼び出しがステップトレースにも残る。
/// </summary>
public sealed class KnowledgeToolFunctions
{
    /// <summary>knowledge_read の返却上限（文字数）。整理役が全文を見るための上限。</summary>
    private const int MaxReadChars = 20000;

    private readonly KnowledgeStore _store;
    private readonly KnowledgeRole _writer;
    private readonly StepRecorder? _recorder;
    private readonly Action<string>? _onToolCalled;

    /// <param name="onToolCalled">
    /// ツール呼び出しの開始通知（窓口チャットのライブ更新用。Issue #28）。
    /// 窓口用に組み立てる場合だけ渡す。通知側の例外は飲み込む。
    /// </param>
    public KnowledgeToolFunctions(
        KnowledgeStore store, KnowledgeRole writer, StepRecorder? recorder = null,
        Action<string>? onToolCalled = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _writer = writer;
        _recorder = recorder;
        _onToolCalled = onToolCalled;
    }

    private void NotifyToolCalled(string toolName)
    {
        try
        {
            _onToolCalled?.Invoke(toolName);
        }
        catch
        {
            // 通知の失敗でツール呼び出しを止めない
        }
    }

    [Description("共有ナレッジの分類へ内容を追記する。気付いた環境の事実、一般化できる教訓、会話で得た人間関係の情報などを残すときに使う。分類は表示名（環境／人間関係・上司／共通教訓／手続きの知恵）か Id で指定する。推測は「推測:」と分かる書き方にすること。出どころは本文に書かない（更新履歴に自動で記録される）。")]
    public string AppendKnowledge(
        [Description("分類の表示名または Id")] string category,
        [Description("追記する内容（Markdown の箇条書きなど、短く具体的に）")] string content,
        [Description("変更概要（任意。更新履歴に残る）")] string? summary = null)
    {
        NotifyToolCalled("knowledge_append");
        string Core() => _store.AppendKnowledge(category, content, _writer, summary);
        return _recorder is null
            ? Core()
            : _recorder.Record("knowledge_append",
                StepRecorder.Summarize($"category={category}, content: {content}"),
                Core, result => result);
    }

    [Description("共有ナレッジの分類の本文を置き換える。誤りの訂正、重複の統合、古い記述の失効に使う。通常の追記には knowledge_append を使うこと。変更前後の本文は更新履歴に残り、人間が後から戻せる。")]
    public string UpdateKnowledge(
        [Description("分類の表示名または Id")] string category,
        [Description("置き換え後の本文全体（見出しやメタデータは含めない）")] string newBody,
        [Description("変更概要（任意。更新履歴に残る）")] string? summary = null)
    {
        NotifyToolCalled("knowledge_update");
        string Core() => _store.UpdateCategoryBody(category, newBody, _writer, summary);
        return _recorder is null
            ? Core()
            : _recorder.Record("knowledge_update",
                StepRecorder.Summarize($"category={category}, newBody（{newBody.Length} 文字）"),
                Core, result => result);
    }

    [Description("共有ナレッジの分類の本文を読む。目次だけが渡されている場合に、内容が必要な分類を指定して読む。")]
    public string ReadKnowledge(
        [Description("分類の表示名または Id")] string category)
    {
        NotifyToolCalled("knowledge_read");
        var body = _store.ReadCategoryBody(category);
        if (body is null)
        {
            return $"分類 '{category}' が見つかりません。";
        }
        return body.Length <= MaxReadChars
            ? body
            : body[..MaxReadChars] +
              $"\n…（長いため先頭 {MaxReadChars} 文字で切りました。全文置換はしないでください）";
    }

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
        return _store.CreateCategory(id, title, summary, parsedRoles, body, _writer);
    }
}

/// <summary>共有ナレッジのツール一式を組み立てる。</summary>
public static class KnowledgeToolBuilder
{
    /// <summary>
    /// 通常の役割（窓口・プランナー・ワーカー）へ渡す追記・更新ツールを組み立てる。
    /// includeRead が true の場合は読み取りも渡す（窓口用。本文は毎ターン配布せず
    /// 目次だけを渡し、必要なときに引く形のため。Issue #43）。
    /// </summary>
    public static IList<AITool> Build(
        KnowledgeStore store, KnowledgeRole writer, StepRecorder? recorder = null,
        Action<string>? onToolCalled = null, bool includeRead = false)
    {
        var host = new KnowledgeToolFunctions(store, writer, recorder, onToolCalled);
        var tools = new List<AITool>();
        if (includeRead)
        {
            tools.Add(Create(host, nameof(KnowledgeToolFunctions.ReadKnowledge), "knowledge_read",
                "共有ナレッジの分類の本文を読む（読み取り専用）。毎ターン渡されるのは目次だけなので、内容が必要なときは分類名を指定して読むこと。"));
        }
        tools.Add(Create(host, nameof(KnowledgeToolFunctions.AppendKnowledge), "knowledge_append",
            "共有ナレッジの分類（環境／人間関係・上司／共通教訓／手続きの知恵）へ追記する。会話で得た人間関係・上司の情報や環境について分かったことはここへ残すこと。推測は「推測:」と分かる書き方にし、出どころは本文に書かない（更新履歴に自動記録される）。"));
        tools.Add(Create(host, nameof(KnowledgeToolFunctions.UpdateKnowledge), "knowledge_update",
            "共有ナレッジの分類の本文を置き換える（訂正・統合・失効用。変更前後は更新履歴に残る）。"));
        return tools;
    }

    /// <summary>
    /// 整理役へ渡すツール一式（読み取り・更新・追記・分類作成）を組み立てる。
    /// </summary>
    public static IList<AITool> BuildForCurator(KnowledgeStore store)
    {
        var host = new KnowledgeToolFunctions(store, KnowledgeRole.Curator);
        return new List<AITool>
        {
            Create(host, nameof(KnowledgeToolFunctions.ReadKnowledge), "knowledge_read",
                "共有ナレッジの分類の本文を読む。"),
            Create(host, nameof(KnowledgeToolFunctions.AppendKnowledge), "knowledge_append",
                "共有ナレッジの分類へ内容を追記する。"),
            Create(host, nameof(KnowledgeToolFunctions.UpdateKnowledge), "knowledge_update",
                "共有ナレッジの分類の本文を置き換える（重複統合・失効用。変更前後は更新履歴に残る）。"),
            Create(host, nameof(KnowledgeToolFunctions.CreateKnowledgeCategory),
                "knowledge_create_category",
                "共有ナレッジに新しい分類を作る（肥大した分類の分割用）。"),
        };
    }

    private static AIFunction Create(object host, string methodName, string name, string description)
    {
        var method = host.GetType().GetMethod(methodName)
                     ?? throw new InvalidOperationException($"メソッド {methodName} が見つかりません。");
        return AIFunctionFactory.Create(method, host, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
        });
    }
}
