using System.Text.Json.Nodes;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf.Sessions;

/// <summary>
/// 窓口のセッション履歴の保存・復元（Phase C / Issue #13、切り分けは
/// Issue #53 続き）。所有者は組み立て側（MafAgentRunner）で、
/// FrontDeskRunner へ注入される。
///
/// エージェントは常駐させず、会話のたびに組み立てる（人格・ツール
/// 絞り込みはその時点の材料で）。残るのはセッション履歴だけで、会話前に
/// 保存ファイルから読み込み、実行後に保存する。メモリ上にエージェントや
/// セッションを保持し続けないため、中止・エラー時は保存しないことで
/// 最後に保存できた状態が残る（無効化という操作は無い）。
/// 会話単位の直列化はこのクラスのロック（会話キーごと）が担い、実行区間
/// （読み込み→実行→保存）を <see cref="RunSerializedAsync{T}"/> で囲む。
/// 関数ツールの作用先（FrontDeskActions）は、エージェント生成に使うため
/// ここで保持し、アプリ側は組み立て側経由で設定する。
///
/// セッションは入口・相手（会話キー）ごとに分けて文脈を混ぜない
/// （会話層の分離は Issue #33）。人格（persona.md、無ければ既定）と
/// 共有ナレッジは入口によらず共通で、使えるツールだけ入口設定で絞る。
/// 保存ファイルも会話ごとに分け、画面チャット分は従来の
/// front-session.json を引き継ぐ。チャットはサイクル実行中にも呼ばれる。
/// </summary>
internal sealed class FrontDeskSessions
{
    private readonly MafAgentRuntime _runtime;

    internal FrontDeskSessions(MafAgentRuntime runtime) => _runtime = runtime;

    // 会話キーごとの直列化ロック。ロック自体だけを保持し、
    // エージェントやセッションは保持しない
    private readonly Dictionary<string, SemaphoreSlim> _locks = new();
    private readonly object _locksGate = new();

    /// <summary>
    /// 窓口セッション保存形式の版。指示文やプロンプト構成を大きく変えたら
    /// 上げ、古い履歴（状況報告モードに寄った文脈等）を引き継がないようにする。
    /// </summary>
    // 版3: 状態スナップショットの常時差し込みを廃止（Issue #43 追加修正）。
    // 版2までの履歴にはスナップショット全文が積み上がっており、そのまま
    // 引き継ぐと状況説明モードが残るため、新規セッションで始める
    private const int FrontSessionVersion = 3;

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合だけ窓口セッションへツール一式を渡す。
    /// 未設定の場合は会話のみ（作用系ツールなし）で動作する。
    /// </summary>
    internal IFrontDeskActions? FrontDeskActions { get; set; }

    /// <summary>
    /// 実行区間（読み込み→実行→保存）を会話単位で直列化する。
    /// 別会話の実行は妨げない。
    /// </summary>
    internal async Task<T> RunSerializedAsync<T>(
        string conversationKey, Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        SemaphoreSlim gate;
        lock (_locksGate)
        {
            if (!_locks.TryGetValue(conversationKey, out gate!))
            {
                gate = new SemaphoreSlim(1, 1);
                _locks[conversationKey] = gate;
            }
        }
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 圧縮でナレッジ本文が失われた可能性があるため、その会話の配布済み
    /// 指紋を破棄して次回は全文を配り直す。中止・エラーで履歴を保存
    /// しなかった場合も、次回に全文を配るため呼ぶ。
    /// </summary>
    internal void ForgetKnowledgeDistribution(string conversationKey) =>
        _runtime.ForgetKnowledgeDistribution($"front:{conversationKey}");

    /// <summary>
    /// 会話ごとにエージェントを組み立て、保存ファイルからセッション履歴を
    /// 読み込む。窓口は枠組み横断で1つのため、ゴールには紐づけず、復元
    /// できない場合は新規セッションを作る。枠組みを切り替えても会話は消えない。
    /// </summary>
    internal async Task<(AIAgent Agent, AgentSession Session)> LoadAsync(
        ConversationContext conversation, CancellationToken cancellationToken)
    {
        var agent = CreateAgent(conversation.Channel);
        var session = await TryRestoreAsync(
                          agent, conversation.ConversationKey, cancellationToken)
                      ?? await agent.CreateSessionAsync(cancellationToken);
        return (agent, session);
    }

    /// <summary>
    /// 窓口用エージェントを作る。store=false 構成＋CompactionProvider（要約圧縮）付き。
    /// 状態に作用する操作は、FrontDeskActions が設定されている場合に限り、
    /// 枠組みへの関数ツール（get_status／add_goal／list_goals／switch_goal／
    /// archive_goal／inject_directive／cancel_current_activity／pause_framework／
    /// resume_framework／respond_attention）として渡す。
    /// 作用はすべてブリッジ経由でエンジン／状態ストアを通る。
    /// 人格は persona.md（無ければ既定）、作法は FrontRules が定義する。
    /// </summary>
    internal AIAgent CreateAgent(
        ConversationChannelConfig channel, bool includeTools = true)
    {
        var chatClient = _runtime.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = AgentNames.FrontDesk,
            ChatOptions = new ChatOptions
            {
                Instructions = FrontDeskPrompts.ComposeInstructions(_runtime.Settings.ResolvedFrontPersona.Text),
                // 入口ごとに使えるツールを絞る（Issue #33 の安全面）
                // 配達文生成（Issue #38）ではツールを持たせない。報告を書く
                // ターンで状態への作用が起きないようにするため
                Tools = !includeTools
                    ? new List<AITool>()
                    : (FrontDeskActions is null
                            ? new List<AITool>()
                            : FrontDeskToolBuilder.Build(
                                FrontDeskActions,
                                toolName => _runtime.Observer.OnFrontDeskToolCalled(
                                    new FrontDeskToolCallInfo(toolName)), channel))
                        .Concat(KnowledgeToolBuilder.Build(
                                _runtime.Knowledge, KnowledgeRole.Front,
                                onToolCalled: toolName => _runtime.Observer.OnFrontDeskToolCalled(
                                    new FrontDeskToolCallInfo(toolName)),
                                // 本文は毎ターン配布せず目次だけ渡すため、
                                // 必要な分類は knowledge_read で引けるようにする
                                includeRead: true)
                            .Where(t => t is AIFunction function
                                        && channel.IsToolAllowed(function.Name)))
                        .ToList(),
                RawRepresentationFactory = MafAgentRuntime.CreateReasoningFactory(
                    _runtime.Settings.ResolvedReasoningEffortFront),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = new AIContextProvider[]
            {
                _runtime.CreateCompactionProvider(chatClient, FrontDeskPrompts.FrontSummarizationPrompt),
            },
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// 保存ファイルから窓口セッションを復元する。ファイルが無い、紐づけが違う、
    /// 壊れている場合は null を返し、呼び出し側が新規セッションで続行する（落とさない）。
    /// 会話の正本は状態ストアの会話履歴にあるため、復元できなくても業務は継続できる。
    /// </summary>
    private async Task<AgentSession?> TryRestoreAsync(
        AIAgent agent, string conversationKey, CancellationToken cancellationToken)
    {
        var path = _runtime.Settings.FrontSessionFilePathFor(conversationKey);
        try
        {
            var wrapper = await AgentSessionFileStore.ReadWrapperAsync(
                path, cancellationToken);
            if (wrapper is null)
            {
                return null;
            }
            // セッション形式の版が違う場合は引き継がない。配達ターン等で
            // 状況報告モードに寄った履歴を切り離すため（Issue #43）。
            // 会話履歴の表示は状態ストア側に残る
            if (wrapper?["version"]?.GetValue<int>() != FrontSessionVersion)
            {
                return null;
            }
            if (AgentSessionFileStore.SessionElement(wrapper) is not { } sessionJson)
            {
                return null;
            }
            return await agent.DeserializeSessionAsync(
                sessionJson, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"窓口セッションを復元できなかったため、新規セッションで続行します: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 実行後のセッション履歴をシリアライズしてファイルへ保存する。
    /// 保存に失敗しても処理は止めず、診断として通知する（次回は最後に
    /// 保存できた状態から再開する）。
    /// </summary>
    internal async Task SaveAsync(
        string conversationKey, AIAgent agent, AgentSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            var sessionJson = await agent.SerializeSessionAsync(
                session, null, cancellationToken);
            var wrapper = new JsonObject
            {
                ["version"] = FrontSessionVersion,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            var path = _runtime.Settings.FrontSessionFilePathFor(conversationKey);
            await AgentSessionFileStore.WriteWrapperAsync(
                path, wrapper, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"窓口セッションの保存に失敗しました（次回は最後に保存できた状態から再開します）: {ex.Message}");
        }
    }
}
