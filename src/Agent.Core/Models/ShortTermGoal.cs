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
    // Verifying / Failed は旧形式（検証基準による合否判定、Issue #30 以前）の
    // 状態値。旧 state.json の読み込み互換のため残すが、新規には使わない。
}

/// <summary>
/// 短期ゴール。狙いと期待する成果物を持ち、完了の判断はワーカーの自己確認と
/// プランナーのステップ評価で行う。合否の物差しとしての検証基準は持たない
/// （Issue #30 で廃止。旧 state.json の criteria フィールドは読み捨てる）。
/// </summary>
public sealed class ShortTermGoal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    /// <summary>長期ゴールへの貢献（なぜこれをやるか）。</summary>
    public string Rationale { get; set; } = string.Empty;
    /// <summary>期待する成果物。</summary>
    public string ExpectedArtifact { get; set; } = string.Empty;
    /// <summary>予算: 最大ステップ数。</summary>
    public int BudgetSteps { get; set; } = 20;
    /// <summary>予算: 最大実行時間。</summary>
    public TimeSpan BudgetTime { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>使うスキルの名前（SKILL.md の name）。未指定なら null。</summary>
    public string? SkillName { get; set; }
    /// <summary>追加ツールID。null は旧データ互換でスキル宣言から解決、空なら既定のみ、要素ありなら計画で選定したID。</summary>
    public List<string>? ToolIds { get; set; }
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
    /// <summary>成果物の所在・証拠（成果物パス・ログ・数値など）。方向確認とステップ評価の材料。</summary>
    public List<string> Evidence { get; set; } = new();
    /// <summary>
    /// ゴールの実現可能性の申告→プランナー判断の記録（Issue #27、#30 で再定義）。
    /// ゴールが作業開始前に是正された場合は、修正前後の期待成果物がここに残る。
    /// この記録より前に保存された旧 state.json では空。
    /// </summary>
    public List<CriteriaFeasibilityRecord> FeasibilityRecords { get; set; } = new();
}
