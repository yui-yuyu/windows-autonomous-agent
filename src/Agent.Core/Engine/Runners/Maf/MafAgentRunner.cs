using System.ClientModel.Primitives;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// Microsoft Agent Framework（MAF）による IAgentRunner 実装（Issue #4）。
/// Azure OpenAI（既定）または Meta Model API（Issue #46）の Responses
/// クライアントをエージェント化して使う。履歴管理は store=false の
/// クライアント側方式に統一する。
///
/// 役割ごとにクラスを分け（Issue #53）、このクラスは組み立てと委譲だけを担う:
/// - MafAgentRuntime: クライアント生成、エージェント生成、単発実行、
///   共有ナレッジ配布などの共有基盤（全インスタンスで共有）。
///   計測の段取りは AgentCallExecutor、途中経過の通知先は組み立て側から
///   注入される IAgentCallObserver（既定は RunnerEventHub）が担う
/// - PlannerRunner / WorkerRunner: 枠組みごとのインスタンス。
///   継続セッションの管理（PlannerSession / WorkerSession）は Runner では
///   なく組み立て側（レジストリ）が所有し、セッションと Runner の組を
///   生成して Runner へ注入する。アーカイブ時の破棄・中止時の無効化は
///   レジストリ経由でセッション側へ届く
/// - FrontDeskRunner: 窓口会話と報告配達文生成。会話ごとの継続セッションは
///   FrontDeskSessions が所有し、ここ（組み立て側）で作って注入する
/// - VerifierRunner: 方向確認（独立セッション、ツールなし）
/// - CuratorRunner: ナレッジ整理（手動トリガー）
/// 指示文は Runners/Prompts 配下に役割ごとに置く。ただしワーカーの文面
/// （指示文合成と kind で切り替わるターンプロンプト）は WorkerAgentFactory
/// が持つ（Issue #53 続き）。
/// </summary>
public sealed class MafAgentRunner : IAgentRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly FrameworkRunnerRegistry<
        PlannerRunner, PlannerSession, WorkerRunner, WorkerSession> _frameworkRunners;
    private readonly FrontDeskSessions _frontSessions;
    private readonly FrontDeskRunner _frontDesk;
    private readonly VerifierRunner _verifier;
    private readonly CuratorRunner _curator;

    public MafAgentRunner(
        AgentSettings settings, IAgentCallObserver observer,
        PipelineTransport? transport = null, ToolSetup? toolSetup = null,
        KnowledgeStore? knowledgeStore = null)
    {
        _runtime = new MafAgentRuntime(settings, observer, transport, toolSetup, knowledgeStore);
        _frameworkRunners = new FrameworkRunnerRegistry<
            PlannerRunner, PlannerSession, WorkerRunner, WorkerSession>(
            framework =>
            {
                var session = new PlannerSession(_runtime, framework);
                return (new PlannerRunner(_runtime, framework, session), session);
            },
            framework =>
            {
                var agentFactory = new WorkerAgentFactory(_runtime, framework);
                var session = new WorkerSession(_runtime, framework, agentFactory);
                return (new WorkerRunner(_runtime, framework, session, agentFactory), session);
            },
            // インスタンスが無い枠組みのアーカイブでは、ランナーを作らず
            // ワーカーセッションの保存ファイルだけを消す
            (frameworkId, _) =>
            {
                WorkerSessionFiles.Delete(
                    _runtime.Settings, frameworkId, ownedInMemory: false,
                    _runtime.Observer.OnDiagnosticLog);
                return Task.CompletedTask;
            });
        _frontSessions = new FrontDeskSessions(_runtime);
        _frontDesk = new FrontDeskRunner(_runtime, _frontSessions);
        _verifier = new VerifierRunner(_runtime);
        _curator = new CuratorRunner(_runtime);
    }

    // 枠組みごとのプランナー／ワーカー（レジストリへ委譲）
    public IPlannerRunner PlannerFor(GoalFramework framework) =>
        _frameworkRunners.PlannerFor(framework);

    public IWorkerRunner WorkerFor(GoalFramework framework) =>
        _frameworkRunners.WorkerFor(framework);

    public Task<bool> InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default) =>
        _frameworkRunners.InvalidateWorkerSessionAsync(frameworkId, cancellationToken);

    public Task DiscardFrameworkAsync(
        GoalFramework framework, CancellationToken cancellationToken = default) =>
        _frameworkRunners.DiscardFrameworkAsync(framework, cancellationToken);

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合だけ窓口セッションへツール一式を渡す。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions
    {
        get => _frontSessions.FrontDeskActions;
        set => _frontSessions.FrontDeskActions = value;
    }

    // 検証者
    public Task<DirectionCheckResult> CheckDirectionAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken) =>
        _verifier.CheckDirectionAsync(framework, goal, result, cancellationToken);

    // 窓口
    public Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken) =>
        _frontDesk.ChatWithFrontDeskAsync(
            state, userMessage, currentPhase, runState, loopError, conversation, cancellationToken);

    public Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken) =>
        _frontDesk.ComposeFrontReportAsync(request, cancellationToken);

    // 整理役
    public Task<KnowledgeCurationResult> CurateKnowledgeAsync(
        CancellationToken cancellationToken) =>
        _curator.CurateKnowledgeAsync(cancellationToken);
}
