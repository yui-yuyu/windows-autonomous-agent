namespace Agent.Core.Models;

/// <summary>ロードマップのステップの状態。</summary>
public enum RoadmapStepStatus
{
    /// <summary>未着手。</summary>
    NotStarted,
    /// <summary>進行中（紐づく短期ゴールが実行中、または着手済み）。</summary>
    InProgress,
    /// <summary>完了（完了条件を満たしたと評価された）。</summary>
    Completed,
}

/// <summary>
/// ロードマップの1ステップ。長期ゴールを達成可能な大きさに分解した単位で、
/// 短期ゴールはこのステップに紐づけて切り出す。完了条件は成果物や記録から
/// 後から確認できる形で書く（検証基準と同じ流儀）。
/// </summary>
public sealed class RoadmapStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>順序（1始まり）。最も手前の未完了ステップが「現在のステップ」になる。</summary>
    public int Order { get; set; }
    public string Title { get; set; } = string.Empty;
    /// <summary>このステップの完了条件（複数可）。</summary>
    public List<string> CompletionCriteria { get; set; } = new();
    public RoadmapStepStatus Status { get; set; } = RoadmapStepStatus.NotStarted;
    /// <summary>状態が最後に評価・更新された時刻。</summary>
    public DateTimeOffset? EvaluatedAt { get; set; }
    /// <summary>直近の評価根拠（なぜその状態と判断したか）。</summary>
    public string EvaluationNote { get; set; } = string.Empty;
}

/// <summary>
/// ロードマップ: 長期ゴールをステップ列に分解した計画。長期ゴールに紐づき、
/// ゴールの版が上がったら（上司役のゴール更新など）作り直す。
/// 旧 state.json には存在しないため、その場合は AgentState.Roadmap が null になり、
/// 次サイクル開始時に生成される。
/// </summary>
public sealed class Roadmap
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>紐づく長期ゴールの Id。</summary>
    public string GoalId { get; set; } = string.Empty;
    /// <summary>生成時点の長期ゴールの版。現在の版とずれていたら陳腐化として作り直す。</summary>
    public int GoalVersion { get; set; }
    /// <summary>ロードマップ自体の版（再生成のたびに上がる想定。現状は生成時に 1）。</summary>
    public int Version { get; set; } = 1;
    public List<RoadmapStep> Steps { get; set; } = new();
    /// <summary>
    /// プランナーが自律適用した軽微な改訂の記録（理由と変更概要）。
    /// 旧 state.json では空で、改訂が適用されるたびに追記される。
    /// </summary>
    public List<RoadmapRevisionRecord> Revisions { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>最も手前の未完了ステップ（現在のステップ）。全て完了なら null。</summary>
    public RoadmapStep? CurrentStep =>
        Steps.Where(s => s.Status != RoadmapStepStatus.Completed)
            .OrderBy(s => s.Order)
            .FirstOrDefault();

    /// <summary>完了済みステップ数。</summary>
    public int CompletedCount => Steps.Count(s => s.Status == RoadmapStepStatus.Completed);

    /// <summary>全ステップが完了しているか。</summary>
    public bool AllStepsCompleted =>
        Steps.Count > 0 && Steps.All(s => s.Status == RoadmapStepStatus.Completed);
}

/// <summary>
/// ロードマップへ自律適用された軽微な改訂の記録。適用のたびに版が上がり、
/// ここへ理由と変更概要が残る（報告と教訓にも同じ内容が残る）。
/// 大幅な組み替え（完了済みステップの変更、長期ゴールの完了条件の変更など）は
/// 自律適用せず、上司役の確認待ちフローへ回すため、ここには残らない。
/// </summary>
public sealed class RoadmapRevisionRecord
{
    /// <summary>改訂が適用された日時。</summary>
    public DateTimeOffset AppliedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>改訂の理由（プランナーの申告）。</summary>
    public string Reason { get; set; } = string.Empty;
    /// <summary>適用した変更の概要（人間可読な箇条書きテキスト）。</summary>
    public string Summary { get; set; } = string.Empty;
    /// <summary>適用後のロードマップの版。</summary>
    public int RoadmapVersion { get; set; }
}
