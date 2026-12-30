using System.Text.Json.Nodes;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf.Sessions;

/// <summary>
/// プランナーの継続セッション管理（Phase A / Issue #11、切り分けは
/// Issue #53 続き）。所有者は組み立て側（レジストリ）で、PlannerRunner
/// へ注入される。Runner は実行のたびにリース（<see cref="AcquireAsync"/>）
/// を借りて「用意して」と頼み、プロンプト組み立て・結果解釈だけを行う。
/// 保存・復元・無効化はここが担う。アーカイブ時はインスタンスを捨てる
/// だけで、保存ファイルは従来どおり残す（レジストリ側の扱い）。
///
/// エンジンの呼び出しは逐次だが、念のためセマフォで直列化する。
/// セッションはこの枠組みのファイルで持ち、長期ゴールの版に紐づける。
/// 別枠組みの文脈は別インスタンスが持つため混ざらない。
/// </summary>
internal sealed class PlannerSession
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly string _sessionFilePath;

    internal string FrameworkId => _framework.Id;

    internal PlannerSession(MafAgentRuntime runtime, GoalFramework framework)
    {
        _runtime = runtime;
        _framework = framework;
        _sessionFilePath = runtime.Settings.PlannerSessionFilePathFor(framework.Id);
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    private AIAgent? _agent;
    private AgentSession? _session;
    private int _goalVersion;

    /// <summary>継続セッションに対応する配布キー（枠組み＋ゴールの版）。</summary>
    internal string KnowledgeKey => $"planner:{FrameworkId}:{_framework.Goal.Version}";

    /// <summary>この枠組みの配布済み指紋だけを破棄する接頭辞。</summary>
    private string KnowledgeKeyPrefix => $"planner:{FrameworkId}:";

    /// <summary>
    /// 圧縮でナレッジ本文が失われた可能性があるため、配布済み指紋を
    /// 破棄して次回は全文を配り直す（実行側のコールバックから呼ばれる）。
    /// </summary>
    internal void ForgetKnowledgeDistribution() =>
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);

    /// <summary>セッションの排他リースを借りる。</summary>
    internal async Task<Lease> AcquireAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        return new Lease(this);
    }

    /// <summary>セッションの排他リース。Dispose でロックを返す。</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly PlannerSession _owner;
        private bool _disposed;

        internal Lease(PlannerSession owner) => _owner = owner;

        /// <summary>用意済みエージェント（EnsureAsync の後に有効）。</summary>
        internal AIAgent Agent => _owner._agent!;

        /// <summary>セッションを用意する。</summary>
        internal Task<AgentSession> EnsureAsync(CancellationToken cancellationToken) =>
            _owner.EnsureAsync(cancellationToken);

        /// <summary>実行後のセッションを保存する。</summary>
        internal Task SaveAsync(CancellationToken cancellationToken) =>
            _owner.SaveAsync(cancellationToken);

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

    /// <summary>
    /// プランナー用エージェントを作る。store=false 構成＋読み取り専用ツール
    /// （file_list / file_read）＋CompactionProvider（要約圧縮）付き。
    /// 指示は生成・提案・評価・報告受領を1つに統合した PlannerPrompts.PlannerInstructions を使う。
    /// </summary>
    private AIAgent CreateAgent()
    {
        var chatClient = _runtime.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = AgentNames.Planner,
            ChatOptions = new ChatOptions
            {
                Instructions = PlannerPrompts.PlannerInstructions,
                Tools = PlannerToolBuilder.Build(FrameworkWorkspace.CreateScopedFileTools(
                        _runtime.Settings.ResolvedWorkFolders, _runtime.Settings.ResolvedWorkRoot,
                        _runtime.Settings.ResolvedFrameworksRoot, _framework))
                    .Concat(KnowledgeToolBuilder.Build(_runtime.Knowledge, KnowledgeRole.Planner))
                    .Concat(FrameworkNoteToolBuilder.Build(_framework, "プランナー"))
                    .ToList(),
                RawRepresentationFactory = MafAgentRuntime.CreateReasoningFactory(
                    _runtime.Settings.ResolvedReasoningEffortPlanner),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = new AIContextProvider[]
            {
                _runtime.CreateCompactionProvider(chatClient, PlannerPrompts.PlannerSummarizationPrompt),
            },
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// この枠組みのプランナーセッションを用意する。メモリ上にあればそれを
    /// 使い、無ければこの枠組みの保存ファイルから復元し、復元できない
    /// 場合は新規セッションを作る。
    /// </summary>
    internal async Task<AgentSession> EnsureAsync(
        CancellationToken cancellationToken)
    {
        var goalVersion = _framework.Goal.Version;
        if (_session is not null && _agent is not null)
        {
            // 再開・版上げ（Issue #35）でも同じ枠組みの文脈を引き継ぐ
            _goalVersion = goalVersion;
            return _session;
        }
        // 初回／無効化後は、この枠組みの文脈を用意し直す
        _agent = CreateAgent();
        _goalVersion = goalVersion;
        _session = await TryRestoreAsync(
                              _framework.Goal.Id, goalVersion, cancellationToken)
                          ?? await _agent.CreateSessionAsync(cancellationToken);
        return _session;
    }

    /// <summary>
    /// 保存ファイルからプランナーセッションを復元する。ファイルが無い、紐づけが違う、
    /// 壊れている場合は null を返し、呼び出し側が新規セッションで続行する（落とさない）。
    /// </summary>
    private async Task<AgentSession?> TryRestoreAsync(
        string goalId, int goalVersion, CancellationToken cancellationToken)
    {
        // 枠組み単位のファイルを優先し、無ければ旧形式の単一ファイルを見る
        // （単一ゴール時代のセッションを、移行先の枠組みへ引き継ぐため。
        // 旧ファイルは goalId／goalVersion が一致する場合だけ引き継ぐ）
        foreach (var path in new[]
                 {
                     _sessionFilePath,
                     _runtime.Settings.PlannerSessionFilePath,
                 })
        {
            try
            {
                var wrapper = await AgentSessionFileStore.ReadWrapperAsync(
                    path, cancellationToken);
                if (wrapper is null)
                {
                    continue;
                }
                var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
                var savedGoalId = wrapper?["goalId"]?.GetValue<string>();
                var savedGoalVersion = wrapper?["goalVersion"]?.GetValue<int>() ?? -1;
                var frameworkMatches = savedFrameworkId is null || savedFrameworkId == FrameworkId;
                if (!frameworkMatches || savedGoalId != goalId || savedGoalVersion > goalVersion)
                {
                    // 別の枠組み／ゴールの文脈は引き継がない
                    continue;
                }
                if (AgentSessionFileStore.SessionElement(wrapper) is not { } sessionJson)
                {
                    continue;
                }
                return await _agent!.DeserializeSessionAsync(
                    sessionJson, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _runtime.Observer.OnDiagnosticLog(
                    $"プランナーセッションを復元できなかったため、新規セッションで続行します: {ex.Message}");
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// プランナーセッションをシリアライズしてファイルへ保存する（ゴールへの紐づけ付き）。
    /// 保存に失敗しても処理は止めず、診断として通知する（文脈はプロセス内では継続する）。
    /// </summary>
    internal async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_agent is null || _session is null)
        {
            return;
        }
        try
        {
            var sessionJson = await _agent.SerializeSessionAsync(
                _session, null, cancellationToken);
            var path = _sessionFilePath;
            var wrapper = new JsonObject
            {
                ["frameworkId"] = FrameworkId,
                // 枠組み Id と長期ゴール Id は同じ値（移行時の紐づけ互換のため両方残す）
                ["goalId"] = FrameworkId,
                ["goalVersion"] = _goalVersion,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            await AgentSessionFileStore.WriteWrapperAsync(
                path, wrapper, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"プランナーセッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションを無効化する。保存ファイルは最後に成功した状態のまま残るため、
    /// 次回はそこから復元して再開できる。
    /// </summary>
    internal void Invalidate()
    {
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);
        _agent = null;
        _session = null;
        _goalVersion = 0;
    }

}
