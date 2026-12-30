using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// 骨格用のダミー実装。MAF／Azure 接続前の配線確認に使う。
/// 決定的な再現ルール:
/// - 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
/// - ロードマップは固定の3ステップを返し、評価は「そのサイクルの短期ゴールが紐づく
///   ステップを、方向確認が軌道上なら完了、軽微な逸脱なら進行中のままにする」規則で
///   進める。そのため素直に回すと4サイクル目（3サイクル目の確認待ちへ承認で応答した後）に
///   長期ゴール達成まで届く。
/// - 方向確認（Issue #30）: 短期ゴールのタイトル／期待成果物に「（重大な逸脱）」が
///   あれば重大な逸脱（確認待ち）、「（逸脱）」があれば軽微な逸脱（プランナー報告で
///   軌道修正）として決定的に再現する。それ以外は軌道上。
/// - ゴールの実現可能性（Issue #27、#30 で再定義）: 短期ゴールのタイトル／期待成果物に
///   マーカーがある場合に決定的に再現する。「（ツールで実現不可能）」は実行冒頭に
///   申告され、プランナー判断で実現可能なゴールへ修正されて完了まで進む。
///   「（申告を退ける）」は申告が却下され、そのまま実行して完了する。
///   「（往復上限）」は修正後もマーカーが残るため申告が繰り返され、往復上限で
///   確認待ちになる。
/// - 共有ナレッジ（Issue #25）: KnowledgeStore が渡された場合、各役割の呼び出しで
///   配布タグに合う分類の配布イベントを発火する（検証者は環境系のみ。フェーズ記録と
///   画面の可視化の配線確認用）。窓口キーワード「ナレッジ追記: 分類 | 内容」で追記、
///   「ナレッジ一覧」で目次を返す。整理役は重複行の除去を決定的に行う。
///   ストアが渡されない場合はナレッジ関連の動作を一切しない。
/// - 停滞検知（Issue #37）: 長期ゴールのタイトルに「（停滞）」があれば、評価で
///   ステップを完了にせず進行中のままにし、3の倍数サイクルの変更提案も出さない。
///   完了ステップ数が増えないまま回り続け、エンジンの停滞検知（既定5サイクル）で
///   確認待ちになる様子を決定的に再現する。
/// - 枠組みメモ（Issue #44）: 実行のたびに記録を枠組みメモへ追記し、
///   framework_note_append のステップとして残す（作業ログファイルは作らない）。
/// - ワーカー文脈の維持（Issue #29）: 実際の文脈は持たないが、枠組み＋長期ゴールの
///   版に紐づく継続状態（新規／同一ゴール継続／前ゴールから引き継ぎ）を追跡し、
///   実行サマリーに明記する。版上げ・破棄（アーカイブ）・無効化（中止）で新規に戻る。
/// </summary>
/// 役割ごとにクラスを分け（Issue #53）、このクラスは組み立てと委譲だけを担う。
/// 共有基盤は DummyAgentRuntime、役割別実装は DummyPlannerRunner /
/// DummyWorkerRunner / DummyFrontDeskRunner / DummyVerifierRunner /
/// DummyCuratorRunner。
public sealed class DummyAgentRunner : IAgentRunner
{
    private readonly DummyAgentRuntime _runtime;
    private readonly DummyPlannerRunner _planner;
    private readonly DummyWorkerRunner _worker;
    private readonly DummyFrontDeskRunner _frontDesk;
    private readonly DummyVerifierRunner _verifier;
    private readonly DummyCuratorRunner _curator;

    public DummyAgentRunner(
        KnowledgeStore? knowledgeStore = null, string? timingLogDirectory = null)
    {
        _runtime = new DummyAgentRuntime(knowledgeStore, timingLogDirectory);
        _planner = new DummyPlannerRunner(_runtime);
        _worker = new DummyWorkerRunner(_runtime);
        _frontDesk = new DummyFrontDeskRunner(_runtime);
        _verifier = new DummyVerifierRunner(_runtime);
        _curator = new DummyCuratorRunner(_runtime);
    }

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合、ダミー窓口の作用系は本物の窓口と同じく
    /// ブリッジ（ツール相当）経由でエンジンへ作用する。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions
    {
        get => _frontDesk.FrontDeskActions;
        set => _frontDesk.FrontDeskActions = value;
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
