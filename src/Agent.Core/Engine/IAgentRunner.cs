using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 短期ゴール候補（貢献／成果物／検証基準／予算をセットで持つ）。
/// RoadmapStepId は、この候補が前進させるロードマップステップの Id。
/// ロードマップが無い場合やモデルが返さなかった場合は null で、
/// エンジンが現在のステップへフォールバックする。
/// </summary>
public sealed record ShortTermGoalProposal(
    string Title,
    string Rationale,
    string ExpectedArtifact,
    IReadOnlyList<string> Criteria,
    int BudgetSteps,
    string? SkillName = null,
    string? RoadmapStepId = null);

/// <summary>
/// 短期ゴール候補の提案結果。消費したトークン量も一緒に返す。
/// 現状把握の過程で長期ゴール自体の変更が必要と判断した場合は、変更提案も一緒に返せる
/// （長期ゴールの変更は確認型事項であり、報告に載って上司役の承認待ちになる）。
/// </summary>
public sealed record ProposalsResult(
    IReadOnlyList<ShortTermGoalProposal> Proposals,
    TokenUsage Usage,
    string? LongTermGoalChangeProposal = null,
    string? ProposedGoalTitle = null,
    string? ProposedGoalDescription = null);

/// <summary>
/// 実行結果。生出力は文脈に入れず、要約と証拠参照だけを返す前提。
/// Steps は Execute 中のツール呼び出しトレース（ワーカーの動き）で、エンジンが
/// 試行記録（CycleAttempt）へ移して保存する。トレースを持たない実装では null。
/// </summary>
public sealed record ExecutionResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> Evidence,
    TokenUsage Usage,
    IReadOnlyList<AttemptStep>? Steps = null);

/// <summary>自己検証の判定。実行とは別セッションで「基準と証拠だけ」から判定させる想定。</summary>
public sealed record VerificationResult(
    bool Passed,
    string Notes,
    TokenUsage Usage);

/// <summary>
/// 改善リトライの上限まで行っても検証が不合格だった場合に、上司役へ出す
/// 「提案形式」の材料。残る論点と推奨案を分けて持つ（確認事項の文面はエンジンが組み立てる）。
/// </summary>
public sealed record EscalationSummaryResult(
    string RemainingIssues,
    string Recommendation,
    TokenUsage Usage);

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
/// </summary>
public sealed record RoadmapEvaluationResult(
    IReadOnlyList<RoadmapStepEvaluation> StepEvaluations,
    bool LongTermGoalAchieved,
    string Notes,
    TokenUsage Usage,
    string? RevisionNote = null);

/// <summary>
/// LLM／エージェント実行の境界。次段階で Microsoft Agent Framework 実装に差し替える。
/// 検証は実行と分離した呼び出しにし、基準の事後緩和を構造的に防ぐ。
/// </summary>
public interface IAgentRunner
{
    /// <summary>
    /// 長期ゴールをステップ列へ分解したロードマップと、長期ゴールの完了条件を作る。
    /// 長期ゴールが有効でロードマップが無い（または陳腐化した）場合にエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapCreationResult> CreateRoadmapAsync(
        AgentState state, CancellationToken cancellationToken);

    /// <summary>
    /// 直近のサイクル報告と証拠から、ロードマップのステップ状態と長期ゴールの
    /// 達成可否を評価する。サイクルの振り返り（Updating）でエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        AgentState state, CycleReport report, CancellationToken cancellationToken);

    /// <summary>現状（状態ファイル相当）から短期ゴール候補を複数提案する。</summary>
    Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken);

    /// <summary>
    /// 短期ゴールを実行する（中位ループの内側）。
    /// verificationFeedback が渡された場合は、前回の検証で不合格になった指摘であり、
    /// その指摘を解消するよう改善して再実行する（検証基準自体は変わらない）。
    /// </summary>
    Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? verificationFeedback, CancellationToken cancellationToken);

    /// <summary>実行前に固定された検証基準と証拠だけで合否を判定する。</summary>
    Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken);

    /// <summary>
    /// 改善リトライ上限まで不合格だった場合に、試行履歴から「残る論点」と「推奨案」を作る。
    /// 上司役への確認は質問形式ではなく、この提案形式で出す。
    /// </summary>
    Task<EscalationSummaryResult> SummarizeEscalationAsync(
        ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts, CancellationToken cancellationToken);
}
