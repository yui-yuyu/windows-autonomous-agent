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
/// プランナーのセッション履歴の保存・復元（Phase A / Issue #11、
/// 切り分けは Issue #53 続き）。所有者は組み立て側（レジストリ）で、
/// PlannerRunner へ注入される。
///
/// エージェントは常駐させず、呼び出しごとに組み立てる。残るのは
/// セッション履歴だけで、呼び出し前に保存ファイルから読み込み、実行後に
/// 保存する。メモリ上にエージェントやセッションを保持し続けないため、
/// 中止・エラー時は保存しないことで最後に保存できた状態が残る
/// （無効化という操作は無い）。枠組み単位の直列化はこのクラスのロックが
/// 担い、実行区間（読み込み→実行→保存）を
/// <see cref="RunSerializedAsync{T}"/> で囲む。アーカイブ時はインスタンスを
/// 捨てるだけで、保存ファイルは従来どおり残す（レジストリ側の扱い）。
///
/// セッションはこの枠組みのファイルで持ち、長期ゴールの版に紐づける。
/// 別枠組みの文脈は別ファイルのため混ざらない。
/// </summary>
internal sealed class PlannerSession
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly string _sessionFilePath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    internal string FrameworkId => _framework.Id;

    internal PlannerSession(MafAgentRuntime runtime, GoalFramework framework)
    {
        _runtime = runtime;
        _framework = framework;
        _sessionFilePath = runtime.Settings.PlannerSessionFilePathFor(framework.Id);
    }

    /// <summary>継続セッションに対応する配布キー（枠組み＋ゴールの版）。</summary>
    internal string KnowledgeKey => $"planner:{FrameworkId}:{_framework.Goal.Version}";

    /// <summary>この枠組みの配布済み指紋だけを破棄する接頭辞。</summary>
    private string KnowledgeKeyPrefix => $"planner:{FrameworkId}:";

    /// <summary>
    /// 圧縮でナレッジ本文が失われた可能性があるため、配布済み指紋を
    /// 破棄して次回は全文を配り直す（実行側のコールバックから呼ばれる）。
    /// 中止・エラーで履歴を保存しなかった場合も、次回に全文を配るため呼ぶ。
    /// </summary>
    internal void ForgetKnowledgeDistribution() =>
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);

    /// <summary>
    /// 実行区間（読み込み→実行→保存）を枠組み単位で直列化する。
    /// エンジンの呼び出しは逐次だが、念のためセマフォで直列化する。
    /// </summary>
    internal async Task<T> RunSerializedAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 1回の呼び出し分として組み立てたエージェントと、読み込んだセッション
    /// 履歴。呼び出しが終われば捨てる（保持し続けない）。GoalVersion は
    /// 読み込み時点の長期ゴールの版で、保存時の紐づけに使う。
    /// </summary>
    internal sealed record PreparedSession(
        AIAgent Agent, AgentSession Session, int GoalVersion);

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
    /// 呼び出しごとにエージェントを組み立て、この枠組みの保存ファイルから
    /// セッション履歴を読み込む。復元できない場合は新規セッションを作る。
    /// </summary>
    internal async Task<PreparedSession> LoadAsync(
        CancellationToken cancellationToken)
    {
        var agent = CreateAgent();
        var goalVersion = _framework.Goal.Version;
        var session = await TryRestoreAsync(
                          agent, _framework.Goal.Id, goalVersion, cancellationToken)
                      ?? await agent.CreateSessionAsync(cancellationToken);
        return new PreparedSession(agent, session, goalVersion);
    }

    /// <summary>
    /// 保存ファイルからプランナーセッションを復元する。ファイルが無い、紐づけが違う、
    /// 壊れている場合は null を返し、呼び出し側が新規セッションで続行する（落とさない）。
    /// </summary>
    private async Task<AgentSession?> TryRestoreAsync(
        AIAgent agent, string goalId, int goalVersion,
        CancellationToken cancellationToken)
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
                return await agent.DeserializeSessionAsync(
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
    /// 実行後のセッション履歴をシリアライズしてファイルへ保存する（ゴールへの
    /// 紐づけ付き）。保存に失敗しても処理は止めず、診断として通知する
    /// （次回は最後に保存できた状態から再開する）。
    /// </summary>
    internal async Task SaveAsync(
        PreparedSession prepared, CancellationToken cancellationToken)
    {
        try
        {
            var sessionJson = await prepared.Agent.SerializeSessionAsync(
                prepared.Session, null, cancellationToken);
            var wrapper = new JsonObject
            {
                ["frameworkId"] = FrameworkId,
                // 枠組み Id と長期ゴール Id は同じ値（移行時の紐づけ互換のため両方残す）
                ["goalId"] = FrameworkId,
                ["goalVersion"] = prepared.GoalVersion,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            await AgentSessionFileStore.WriteWrapperAsync(
                _sessionFilePath, wrapper, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"プランナーセッションの保存に失敗しました（次回は最後に保存できた状態から再開します）: {ex.Message}");
        }
    }
}
