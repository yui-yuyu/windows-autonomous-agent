namespace Agent.Core.Models;

/// <summary>短期ゴールの状態。</summary>
public enum ShortTermGoalStatus
{
    Proposed,
    Running,
    Verifying,
    Completed,
    Failed,
    Escalated,
    /// <summary>上司の介入（窓口の cancel_current_activity）で中止された。</summary>
    Cancelled,
}

/// <summary>
/// 短期ゴール。検証基準（Criteria）は実行前に固定し、事後に緩めない。
/// </summary>
public sealed class ShortTermGoal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    /// <summary>長期ゴールへの貢献（なぜこれをやるか）。</summary>
    public string Rationale { get; set; } = string.Empty;
    /// <summary>期待する成果物。</summary>
    public string ExpectedArtifact { get; set; } = string.Empty;
    /// <summary>検証基準。実行前にセットで固定する。</summary>
    public List<string> Criteria { get; set; } = new();
    /// <summary>予算: 最大ステップ数。</summary>
    public int BudgetSteps { get; set; } = 20;
    /// <summary>予算: 最大実行時間。</summary>
    public TimeSpan BudgetTime { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>使うスキルの名前（SKILL.md の name）。未指定なら null。</summary>
    public string? SkillName { get; set; }
    /// <summary>
    /// 紐づくロードマップステップの Id。この短期ゴールがどのステップを前進させるか。
    /// ロードマップが無い、または旧 state.json のゴールでは null。
    /// </summary>
    public string? RoadmapStepId { get; set; }
    public ShortTermGoalStatus Status { get; set; } = ShortTermGoalStatus.Proposed;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>実行結果の要約。</summary>
    public string ResultSummary { get; set; } = string.Empty;
    /// <summary>自己検証の証拠（成果物パス・ログ・数値など）。</summary>
    public List<string> Evidence { get; set; } = new();
    /// <summary>自己検証の判定メモ。</summary>
    public string VerificationNotes { get; set; } = string.Empty;
    /// <summary>
    /// 検証基準の実現可能性の申告→プランナー判断の記録（Issue #27）。
    /// 基準が作業開始前に是正された場合は、修正前後の基準がここに残る。
    /// この記録より前に保存された旧 state.json では空。
    /// </summary>
    public List<CriteriaFeasibilityRecord> FeasibilityRecords { get; set; } = new();
}
