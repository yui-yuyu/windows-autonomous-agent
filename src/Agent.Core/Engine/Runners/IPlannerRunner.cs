using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// 短期ゴール候補（狙い／期待する成果物／予算をセットで持つ）。
/// RoadmapStepId は、この候補が前進させるロードマップステップの Id。
/// ロードマップが無い場合やモデルが返さなかった場合は null で、
/// エンジンが現在のステップへフォールバックする。
/// </summary>
public sealed record ShortTermGoalProposal(
    string Title,
    string Rationale,
    string ExpectedArtifact,
    int BudgetSteps,
    string? SkillName = null,
    string? RoadmapStepId = null);

/// <summary>
/// 短期ゴール候補の提案結果。消費したトークン量も一緒に返す。
/// 現状把握の過程で長期ゴール自体の変更が必要と判断した場合は、変更提案も一緒に返せる
/// （長期ゴールの変更は確認型事項であり、報告に載って上司役の承認待ちになる）。
/// RoadmapRevision は、成果物や現状を見てロードマップ自体の見直しが必要と判断した場合の
/// 改訂案。軽微な改訂（未着手ステップの完了条件の具体化、ステップの分割・追加、
/// 未着手ステップの順序変更）はエンジンが理由つきで自律適用し、完了済みステップの
/// 変更、進行中ステップの完了条件の変更（作業の途中で物差しを変えないため）、
/// 長期ゴールの完了条件の変更を含むものは適用せず、長期ゴール変更提案として
/// 確認待ちフローへ回す（分類と適用はエンジン側の責務）。
/// </summary>
public sealed record ProposalsResult(
    IReadOnlyList<ShortTermGoalProposal> Proposals,
    TokenUsage Usage,
    string? LongTermGoalChangeProposal = null,
    string? ProposedGoalTitle = null,
    string? ProposedGoalDescription = null,
    RoadmapRevisionProposal? RoadmapRevision = null);

/// <summary>ロードマップ改訂の変更種別。</summary>
public enum RoadmapRevisionKind
{
    /// <summary>未完了ステップの完了条件を具体化する（進行中ステップは自動適用しない）。</summary>
    RefineCriteria,
    /// <summary>未完了ステップを複数のステップへ分割する。</summary>
    SplitStep,
    /// <summary>新しいステップを追加する。</summary>
    AddStep,
    /// <summary>ステップの順序を変更する（完了済みステップの位置は変えない範囲で）。</summary>
    ReorderSteps,
    /// <summary>完了済みステップの変更（自律適用しない）。</summary>
    ChangeCompletedStep,
    /// <summary>長期ゴールの完了条件の変更（自律適用しない）。</summary>
    ChangeGoalCriteria,
}

/// <summary>改訂で新設されるステップの下書き。</summary>
public sealed record RoadmapStepDraft(
    string Title,
    IReadOnlyList<string> CompletionCriteria);

/// <summary>
/// ロードマップ改訂の変更1件。
/// StepId は対象ステップ（AddStep では挿入位置の直前のステップ。null なら末尾へ追加）。
/// CompletionCriteria は RefineCriteria の新しい完了条件。
/// NewSteps は SplitStep の分割先／AddStep の追加ステップ。
/// StepOrder は ReorderSteps の変更後のステップ Id の並び（全ステップ分）。
/// </summary>
public sealed record RoadmapStepRevision(
    RoadmapRevisionKind Kind,
    string? StepId = null,
    IReadOnlyList<string>? CompletionCriteria = null,
    IReadOnlyList<RoadmapStepDraft>? NewSteps = null,
    IReadOnlyList<string>? StepOrder = null);

/// <summary>
/// ロードマップ改訂案。理由と変更の集合。自律適用できるかどうかはエンジンが
/// 変更内容とステップの現在状態から分類する（申告だけでは決めない）。
/// </summary>
public sealed record RoadmapRevisionProposal(
    string Reason,
    IReadOnlyList<RoadmapStepRevision> Revisions);

/// <summary>
/// ゴールの実現可能性の申告に対するプランナーの判断結果（Issue #27、#30 で再定義）。
/// RevisedExpectedArtifact／RevisedRationale は Decision が RevisedCriteria
/// （ゴール修正）のときの修正後の期待成果物・狙い、NewSkillName は Decision が
/// ChangedSkill のときの変更後のスキル名（null は「スキル無し＝ファイル基本
/// ツールのみ」への変更を表す）。
/// </summary>
public sealed record GoalFeasibilityJudgment(
    CriteriaFeasibilityDecision Decision,
    string Reason,
    TokenUsage Usage,
    string? RevisedExpectedArtifact = null,
    string? RevisedRationale = null,
    string? NewSkillName = null);

/// <summary>
/// ロードマップ生成の結果。ロードマップ本体と、長期ゴール自体の完了条件
/// （達成の定義）を併せて返す。エンジンが状態へ保存する。
/// </summary>
public sealed record RoadmapCreationResult(
    Roadmap Roadmap,
    IReadOnlyList<string> GoalCompletionCriteria,
    TokenUsage Usage);

/// <summary>ロードマップのステップ1件分の評価（状態と根拠）。</summary>
public sealed record RoadmapStepEvaluation(
    string StepId,
    RoadmapStepStatus Status,
    string Rationale);

/// <summary>
/// ロードマップ評価の結果。ステップごとの状態評価と、長期ゴールの達成可否。
/// RevisionNote はロードマップ自体の組み替えが必要と判断した場合の申し送り
/// （エンジンが教訓へ残す。自動で組み替えることはしない）。
/// FrontDeskHandover はプランナーがゴールと目的に照らして書く窓口への申し送り
/// （Issue #36。依頼者向け報告として報告へ保存され、配達文の本文になる）。
/// </summary>
public sealed record RoadmapEvaluationResult(
    IReadOnlyList<RoadmapStepEvaluation> StepEvaluations,
    bool LongTermGoalAchieved,
    string Notes,
    TokenUsage Usage,
    string? RevisionNote = null,
    string? FrontDeskHandover = null);

/// <summary>
/// プランナーの境界（Issue #53）。ロードマップ生成・短期ゴール提案・
/// ロードマップ評価・サイクル結果と上司指示の受領・実現可能性判断を担う。
/// 状態を書き換えるのはエンジン側で、プランナーは構造化結果を返すだけ。
/// インスタンスは枠組みごとに作られ、生成時に frameworkId が固定される
/// （取得は IFrameworkRunnerRegistry.PlannerFor）。
/// </summary>
public interface IPlannerRunner
{
    /// <summary>このプランナーが担当する枠組みの Id（生成時に固定）。</summary>
    string FrameworkId { get; }

    /// <summary>
    /// 長期ゴールをステップ列へ分解したロードマップと、長期ゴールの完了条件を作る。
    /// 長期ゴールが有効でロードマップが無い（または陳腐化した）場合にエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapCreationResult> CreateRoadmapAsync(
        GoalFramework framework, CancellationToken cancellationToken);

    /// <summary>
    /// 直近のサイクル報告と証拠から、ロードマップのステップ状態と長期ゴールの
    /// 達成可否を評価する。サイクルの振り返り（Updating）でエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken);

    /// <summary>枠組みの現状（長期ゴール・目的・ロードマップ・進捗）から短期ゴール候補を複数提案する。</summary>
    Task<ProposalsResult> ProposeShortTermGoalsAsync(
        GoalFramework framework, CancellationToken cancellationToken);

    /// <summary>
    /// 1サイクルの結果（短期ゴールの完了内容・証拠・方向確認の結果・ステップ評価の要約）を
    /// プランナーへ「報告」として投入し、次の提案の前に文脈へ蓄積させる。
    /// プランナーが継続セッションを持つ実装（MAF）では文脈に残り、次回以降の提案・
    /// 評価が過去の結果と成果物を踏まえたものになる。継続文脈を持たない実装では
    /// 何もせず TokenUsage.Zero を返してよい。戻り値は消費トークン量。
    /// </summary>
    Task<TokenUsage> ReportCycleResultAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken);

    /// <summary>
    /// ワーカーの実現可能性の申告（与えられたツールではゴール自体を実現できない）
    /// について、プランナーが判断する（Issue #27、#30 で再定義）。判断は
    /// 「ゴールを修正する／スキル（ツール）を追加・変更する／申告を退けてそのまま
    /// 実行させる」のいずれか。自己申告を鵜呑みにせず、ゴールが本当にツールで
    /// 実現できないのか、作業の工夫で実現できるのかを見分ける。ゴール修正は
    /// 作業開始前の是正であり、目的やロードマップステップの完了条件そのものを
    /// 緩めるものではない。既定実装は申告を退ける（安全側）。
    /// </summary>
    Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
        => Task.FromResult(new GoalFeasibilityJudgment(
            CriteriaFeasibilityDecision.Rejected,
            "この実装では実現可能性の判断を行わないため、申告を退けてそのまま実行させます。",
            TokenUsage.Zero));

    /// <summary>
    /// 上司役の自由文の指示を、その枠組みのプランナーへ投入し、文脈へ蓄積させる
    /// （サイクル結果報告と同じ流儀）。指示の正本は状態ストア側
    /// （GoalFramework.SupervisorInstructions）にあり、継続文脈を持たない実装では
    /// 何もせず TokenUsage.Zero を返してよい。戻り値は消費トークン量。
    /// </summary>
    Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction, CancellationToken cancellationToken);
}
