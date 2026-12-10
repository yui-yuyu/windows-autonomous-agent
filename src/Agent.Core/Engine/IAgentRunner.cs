using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>短期ゴール候補（貢献／成果物／検証基準／予算をセットで持つ）。</summary>
public sealed record ShortTermGoalProposal(
    string Title,
    string Rationale,
    string ExpectedArtifact,
    IReadOnlyList<string> Criteria,
    int BudgetSteps,
    string? SkillName = null);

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

/// <summary>実行結果。生出力は文脈に入れず、要約と証拠参照だけを返す前提。</summary>
public sealed record ExecutionResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> Evidence,
    TokenUsage Usage);

/// <summary>自己検証の判定。実行とは別セッションで「基準と証拠だけ」から判定させる想定。</summary>
public sealed record VerificationResult(
    bool Passed,
    string Notes,
    TokenUsage Usage);

/// <summary>
/// LLM／エージェント実行の境界。次段階で Microsoft Agent Framework 実装に差し替える。
/// 検証は実行と分離した呼び出しにし、基準の事後緩和を構造的に防ぐ。
/// </summary>
public interface IAgentRunner
{
    /// <summary>現状（状態ファイル相当）から短期ゴール候補を複数提案する。</summary>
    Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken);

    /// <summary>短期ゴールを実行する（中位ループの内側）。</summary>
    Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, CancellationToken cancellationToken);

    /// <summary>実行前に固定された検証基準と証拠だけで合否を判定する。</summary>
    Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken);
}
