using System.ClientModel.Primitives;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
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
///   共有ナレッジ配布、イベント発火などの共有基盤
/// - PlannerRunner: ロードマップ生成・提案・評価・報告受領・実現可能性判断
/// - WorkerRunner: 短期ゴールの実行（枠組み単位の継続セッション）
/// - FrontDeskRunner: 窓口会話と報告配達文生成（入口・相手ごとの継続セッション）
/// - VerifierRunner: 方向確認（独立セッション、ツールなし）
/// - CuratorRunner: ナレッジ整理（手動トリガー）
/// 指示文は Runners/Prompts 配下に役割ごとに置く。
/// </summary>
public sealed class MafAgentRunner : IAgentRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly PlannerRunner _planner;
    private readonly WorkerRunner _worker;
    private readonly FrontDeskRunner _frontDesk;
    private readonly VerifierRunner _verifier;
    private readonly CuratorRunner _curator;

    public MafAgentRunner(
        AgentSettings settings, PipelineTransport? transport = null, ToolSetup? toolSetup = null,
        KnowledgeStore? knowledgeStore = null)
    {
        _runtime = new MafAgentRuntime(settings, transport, toolSetup, knowledgeStore);
        _planner = new PlannerRunner(_runtime);
        _worker = new WorkerRunner(_runtime);
        _frontDesk = new FrontDeskRunner(_runtime);
        _verifier = new VerifierRunner(_runtime);
        _curator = new CuratorRunner(_runtime);
    }

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合だけ窓口セッションへツール一式を渡す。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions
    {
        get => _frontDesk.FrontDeskActions;
        set => _frontDesk.FrontDeskActions = value;
    }

    /// <summary>継続セッションに関する診断通知（復元失敗、フォールバック等）。</summary>
    public event Action<string>? DiagnosticLog
    {
        add => _runtime.DiagnosticLog += value;
        remove => _runtime.DiagnosticLog -= value;
    }

    public event Action<AttemptStep>? StepRecorded
    {
        add => _runtime.StepRecorded += value;
        remove => _runtime.StepRecorded -= value;
    }

    public event Action<TokenUsage>? ApiCallCompleted
    {
        add => _runtime.ApiCallCompleted += value;
        remove => _runtime.ApiCallCompleted -= value;
    }

    public event Action<ApiCallTiming>? ApiCallMeasured
    {
        add => _runtime.ApiCallMeasured += value;
        remove => _runtime.ApiCallMeasured -= value;
    }

    public event Action<CompactionDetectedInfo>? CompactionDetected
    {
        add => _runtime.CompactionDetected += value;
        remove => _runtime.CompactionDetected -= value;
    }

    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed
    {
        add => _runtime.KnowledgeDistributed += value;
        remove => _runtime.KnowledgeDistributed -= value;
    }

    public event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled
    {
        add => _runtime.FrontDeskToolCalled += value;
        remove => _runtime.FrontDeskToolCalled -= value;
    }

    // プランナー
    public Task<RoadmapCreationResult> CreateRoadmapAsync(
        GoalFramework framework, CancellationToken cancellationToken) =>
        _planner.CreateRoadmapAsync(framework, cancellationToken);

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken) =>
        _planner.EvaluateRoadmapAsync(framework, report, cancellationToken);

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        GoalFramework framework, CancellationToken cancellationToken) =>
        _planner.ProposeShortTermGoalsAsync(framework, cancellationToken);

    public Task<TokenUsage> ReportCycleResultAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken) =>
        _planner.ReportCycleResultAsync(framework, report, cancellationToken);

    public Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken) =>
        _planner.JudgeGoalFeasibilityAsync(framework, goal, declarations, cancellationToken);

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction,
        CancellationToken cancellationToken) =>
        _planner.ReportSupervisorInstructionAsync(framework, instruction, cancellationToken);

    // ワーカー
    public Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken) =>
        _worker.ExecuteAsync(framework, goal, feasibilityDirective, cancellationToken);

    public Task DiscardWorkerSessionAsync(
        string frameworkId, string? goalId, CancellationToken cancellationToken = default) =>
        _worker.DiscardWorkerSessionAsync(frameworkId, goalId, cancellationToken);

    public Task InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default) =>
        _worker.InvalidateWorkerSessionAsync(frameworkId, cancellationToken);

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
