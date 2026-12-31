using Agent.Core.Settings;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>役割別の指示、ツール、推論設定から履歴をクライアント側で管理するエージェントを作る。</summary>
internal sealed class MafAgentFactory(AgentSettings settings, MafChatClientFactory chatClients)
{
    /// <summary>継続セッションだけ要約プロンプトを渡し、同じクライアントで履歴を圧縮する。</summary>
    internal AIAgent CreateAgent(
        string name, string instructions, IList<AITool>? tools, string reasoningEffort,
        string? summarizationPrompt = null)
    {
        var chatClient = chatClients.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools,
                RawRepresentationFactory = CreateReasoningFactory(reasoningEffort),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = summarizationPrompt is null
                ? null
                : new AIContextProvider[] { CreateCompactionProvider(chatClient, summarizationPrompt) },
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// 役割の推論 effort（reasoning effort）を Responses リクエストへ載せるための
    /// RawRepresentationFactory を作る。Microsoft.Extensions.AI の ReasoningEffort 列挙には
    /// minimal が無いため、ChatOptions.Reasoning では全段階を表現できない。代わりに
    /// OpenAI SDK の CreateResponseOptions を土台として渡し、ReasoningOptions だけを
    /// 設定する方式にする（入力・モデル・ツール・store=false はクライアント側が
    /// その土台へ上書き／合成するため、既存の構成と競合しないことをワイヤー実測で確認済み）。
    /// </summary>
    private static Func<IChatClient, object?> CreateReasoningFactory(string canonicalEffort) =>
        _ => CreateResponseOptionsWithReasoning(canonicalEffort);

    // CreateResponseOptions / ResponseReasoningOptions / ResponseReasoningEffortLevel は
    // OpenAI SDK 2.15 では実験的 API（OPENAI001）。署名にも現れるため、ヘルパー2つを
    // まとめて局所抑止の範囲に入れる。
#pragma warning disable OPENAI001
    /// <summary>正規化済み effort 文字列から CreateResponseOptions を作る。</summary>
    private static CreateResponseOptions CreateResponseOptionsWithReasoning(string canonicalEffort) =>
        new()
        {
            ReasoningOptions = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = ToEffortLevel(canonicalEffort),
            },
        };

    /// <summary>正規化済み effort 文字列を OpenAI SDK の段階値へ対応付ける。未知の値は xhigh に倒す。</summary>
    private static ResponseReasoningEffortLevel ToEffortLevel(string canonicalEffort) =>
        canonicalEffort switch
        {
            "none" => ResponseReasoningEffortLevel.None,
            "minimal" => ResponseReasoningEffortLevel.Minimal,
            "low" => ResponseReasoningEffortLevel.Low,
            "medium" => ResponseReasoningEffortLevel.Medium,
            "high" => ResponseReasoningEffortLevel.High,
            _ => ResponseReasoningEffortLevel.ExtraHigh,
        };
#pragma warning restore OPENAI001

    /// <summary>
    /// 文脈圧縮プロバイダを作る。要約戦略を主とし、トリガーはトークン数ベース
    /// （AgentSettings の ResolvedPlannerCompactionTriggerTokens / TargetTokens。
    /// ワーカー、プランナー、窓口で共用する）。要約生成にも同じ store=false クライアントを使う。
    /// 実験的 API のため MAAI001 を抑止する。
    /// </summary>
#pragma warning disable MAAI001
    private CompactionProvider CreateCompactionProvider(
        IChatClient chatClient, string summarizationPrompt)
    {
        var triggerTokens = Math.Max(10, settings.ResolvedPlannerCompactionTriggerTokens);
        var targetTokens = Math.Clamp(settings.ResolvedPlannerCompactionTargetTokens, 5, triggerTokens - 1);
        var strategy = new SummarizationCompactionStrategy(
            chatClient,
            CompactionTriggers.TokensExceed(triggerTokens),
            minimumPreservedGroups: 10,
            summarizationPrompt: summarizationPrompt,
            target: CompactionTriggers.TokensBelow(targetTokens));
        return new CompactionProvider(strategy);
    }
#pragma warning restore MAAI001
}
