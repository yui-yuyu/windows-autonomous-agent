using System.Text.Json.Nodes;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Microsoft.Agents.AI;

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
/// <see cref="RunTurnAsync{T}"/> で囲む。アーカイブ時はインスタンスを
/// 捨てるだけで、保存ファイルは従来どおり残す（レジストリ側の扱い）。
///
/// セッションはこの枠組みのファイルで持ち、長期ゴールの版に紐づける。
/// 別枠組みの文脈は別ファイルのため混ざらない。
/// </summary>
internal sealed class PlannerSession
{
    private readonly AgentSettings _settings;
    private readonly KnowledgeStore _knowledge;
    private readonly IAgentCallObserver _observer;
    private readonly MafAgentFactory _agents;
    private readonly GoalFramework _framework;
    private readonly string _sessionFilePath;
    private readonly SessionGate _gate = new();

    internal string FrameworkId => _framework.Id;

    internal PlannerSession(
        AgentSettings settings, KnowledgeStore knowledge, IAgentCallObserver observer,
        MafAgentFactory agents, GoalFramework framework)
    {
        _settings = settings;
        _knowledge = knowledge;
        _observer = observer;
        _agents = agents;
        _framework = framework;
        _sessionFilePath = settings.PlannerSessionFilePathFor(framework.Id);
    }

    private KnowledgeDistributionState Distribution => _gate.Distribution;

    /// <summary>
    /// 実行区間（読み込み→実行→保存）を枠組み単位で直列化する。
    /// エンジンの呼び出しは逐次だが、念のためセマフォで直列化する。
    /// </summary>
    internal Task<T> RunTurnAsync<T>(
        Func<PreparedSession, KnowledgeDistributionState, CancellationToken, Task<ObservedAgentRun>> execute,
        Func<ObservedAgentRun, T> projectResult,
        CancellationToken cancellationToken) =>
        _gate.RunAsync(async () =>
        {
            var prepared = await LoadAsync(cancellationToken);
            var run = await execute(prepared, Distribution, cancellationToken);
            var projected = projectResult(run);
            cancellationToken.ThrowIfCancellationRequested();
            await SaveAsync(prepared, cancellationToken);
            return projected;
        }, cancellationToken);

    /// <summary>
    /// 1回の呼び出し分として組み立てたエージェントと、読み込んだセッション
    /// 履歴。呼び出しが終われば捨てる（保持し続けない）。GoalVersion は
    /// 読み込み時点の長期ゴールの版で、保存時の紐づけに使う。
    /// </summary>
    internal sealed record PreparedSession(
        AIAgent Agent, AgentSession Session, int GoalVersion);

    /// <summary>
    /// プランナー用エージェントを作る。store=false 構成＋枠組み用のファイル・ナレッジ・メモツール
    /// ＋CompactionProvider（要約圧縮）付き。
    /// 指示は生成・提案・評価・報告受領を1つに統合した PlannerPrompts.PlannerInstructions を使う。
    /// </summary>
    private AIAgent CreateAgent()
    {
        var instructions = PlannerPrompts.PlannerInstructions;
        var tools = PlannerToolBuilder.Build(FrameworkWorkspace.CreateScopedFileTools(
                _settings.ResolvedWorkFolders, _settings.ResolvedWorkRoot,
                _settings.ResolvedFrameworksRoot, _framework))
            .Concat(KnowledgeToolBuilder.Build(_knowledge, KnowledgeRole.Planner))
            .Concat(FrameworkNoteToolBuilder.Build(_framework, "プランナー"))
            .ToList();
        return _agents.CreateAgent(
            AgentNames.Planner, instructions, tools,
            _settings.ResolvedReasoningEffortPlanner, PlannerPrompts.PlannerSummarizationPrompt);
    }

    /// <summary>
    /// 呼び出しごとにエージェントを組み立て、この枠組みの保存ファイルから
    /// セッション履歴を読み込む。復元できない場合は新規セッションを作る。
    /// </summary>
    private async Task<PreparedSession> LoadAsync(
        CancellationToken cancellationToken)
    {
        var agent = CreateAgent();
        var goalVersion = _framework.Goal.Version;
        var session = await TryRestoreAsync(
            agent, _framework.Goal.Id, goalVersion, cancellationToken);
        if (session is null)
        {
            Distribution.Forget();
            session = await agent.CreateSessionAsync(cancellationToken);
        }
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
                     _settings.PlannerSessionFilePath,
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
                _observer.OnDiagnosticLog(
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
    private async Task SaveAsync(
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
            Distribution.Forget();
            _observer.OnDiagnosticLog(
                $"プランナーセッションの保存に失敗しました（次回は最後に保存できた状態から再開します）: {ex.Message}");
        }
    }
}
