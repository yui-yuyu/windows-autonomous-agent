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
/// 窓口の継続セッション管理（Phase C / Issue #13、切り分けは Issue #53
/// 続き）。所有者は組み立て側（MafAgentRunner）で、FrontDeskRunner へ
/// 注入される。Runner は実行のたびにリース（<see cref="AcquireAsync"/>）
/// を借りて「用意して」と頼み、プロンプト組み立て・応答解釈だけを行う。
/// 保存・復元・無効化と、エージェント生成（人格・ツール絞り込み）は
/// ここが担う。関数ツールの作用先（FrontDeskActions）も、エージェント
/// 生成に使うためここで保持し、アプリ側は組み立て側経由で設定する。
///
/// セッションは入口・相手（会話キー）ごとに分けて文脈を混ぜない
/// （会話層の分離は Issue #33）。人格（persona.md、無ければ既定）と
/// 共有ナレッジは入口によらず共通で、使えるツールだけ入口設定で絞る。
/// 保存ファイルも会話ごとに分け、画面チャット分は従来の
/// front-session.json を引き継ぐ。チャットはサイクル実行中にも
/// 呼ばれるため、プランナーとは別のセマフォで直列化する。
/// </summary>
internal sealed class FrontDeskSessions
{
    private readonly MafAgentRuntime _runtime;

    internal FrontDeskSessions(MafAgentRuntime runtime) => _runtime = runtime;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (AIAgent Agent, AgentSession Session)> _sessions = new();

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

    /// <summary>セッション集まりの排他リースを借りる。</summary>
    internal async Task<Lease> AcquireAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        return new Lease(this);
    }

    /// <summary>セッション集まりの排他リース。Dispose でロックを返す。</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly FrontDeskSessions _owner;
        private bool _disposed;

        internal Lease(FrontDeskSessions owner) => _owner = owner;

        /// <summary>その会話のセッションを用意する。</summary>
        internal Task<(AIAgent Agent, AgentSession Session)> EnsureAsync(
            ConversationContext conversation, CancellationToken cancellationToken) =>
            _owner.EnsureAsync(conversation, cancellationToken);

        /// <summary>実行後のセッションを保存する。</summary>
        internal Task SaveAsync(
            string conversationKey, CancellationToken cancellationToken) =>
            _owner.SaveAsync(conversationKey, cancellationToken);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _owner._lock.Release();
        }
    }

    // ===== 窓口の継続セッション（Phase C / Issue #13） =====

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
            Name = "FrontDesk",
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
    /// 窓口セッションを用意する。窓口は枠組み横断で1つのため、ゴールには紐づけず、
    /// メモリ上にあればそれを使い、無ければ保存ファイルから復元する。
    /// 枠組みを切り替えても会話は消えない。
    /// </summary>
    internal async Task<(AIAgent Agent, AgentSession Session)> EnsureAsync(
        ConversationContext conversation, CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(conversation.ConversationKey, out var existing))
        {
            return existing;
        }
        var agent = CreateAgent(conversation.Channel);
        var session = await TryRestoreAsync(
                          agent, conversation.ConversationKey, cancellationToken)
                      ?? await agent.CreateSessionAsync(cancellationToken);
        var entry = (agent, session);
        _sessions[conversation.ConversationKey] = entry;
        return entry;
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
    /// 窓口セッションをシリアライズしてファイルへ保存する（ゴールへの紐づけ付き）。
    /// 保存に失敗しても処理は止めず、診断として通知する（文脈はプロセス内では継続する）。
    /// </summary>
    internal async Task SaveAsync(
        string conversationKey, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(conversationKey, out var entry))
        {
            return;
        }
        try
        {
            var sessionJson = await entry.Agent.SerializeSessionAsync(
                entry.Session, null, cancellationToken);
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
                $"窓口セッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションを無効化する。保存ファイルは最後に成功した状態のまま残るため、
    /// 次回はそこから復元して再開できる。
    /// </summary>
    internal void Invalidate(string conversationKey)
    {
        _runtime.ForgetKnowledgeDistribution($"front:{conversationKey}");
        _sessions.Remove(conversationKey);
    }

    /// <summary>
    /// 窓口の継続セッションで1ターン実行し、応答テキストとトークン使用量を返す。
    /// 実行後はセッションを保存する。セッションログの種別は front-chat とする。
}
