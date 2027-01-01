using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Verifier;

/// <summary>
/// 検証者による方向確認の判定（Issue #30）。実行とは別セッションで、目的・
/// 長期ゴール・現在のステップ・短期ゴール・作業概要・成果物の所在
/// （とステップトレースの要約）だけから、作業が目的・範囲から外れていないかを
/// 粗い2値で判定する。成果物の品質・細部の合否・基準充足は判定しない
/// （品質確認は作業ステップ／スキルの中で行う）。
/// Severity が Major（目的と無関係な作業、非ゴール違反、インジェクションの
/// 疑い等）の場合は確認待ちへ回し、Minor の場合はプランナーへの報告に含めて
/// 次の短期ゴールで軌道修正する。Notes は人間とプランナーが読む要約文。
/// </summary>
public sealed record DirectionCheckResult(
    bool OnTrack,
    DriftSeverity Severity,
    string DriftReason,
    string Evidence,
    string Notes,
    TokenUsage Usage);

/// <summary>
/// 検証者の境界（Issue #53）。方向確認専任で、実行とは分離した
/// 独立セッションの呼び出しにし、作業者の自己評価や推論過程を持ち込まない。
/// </summary>
public interface IVerifierRunner
{
    /// <summary>
    /// ワーカーが短期ゴールを終えた後に、検証者が方向確認を行う（Issue #30）。
    /// 見るのは目的・長期ゴール・現在のステップ・短期ゴール・作業概要・成果物の
    /// 所在（とステップトレースの要約）で、判定は「軌道上／逸脱（理由と根拠）」の
    /// 粗い2値。成果物の品質・細部の合否は判定しない。共有ナレッジは環境系のみを
    /// 渡し、ワーカーの自己評価・推論過程は渡さない。
    /// </summary>
    Task<DirectionCheckResult> CheckDirectionAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken);
}
