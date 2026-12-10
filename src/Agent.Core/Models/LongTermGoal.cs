namespace Agent.Core.Models;

/// <summary>長期ゴールの状態。</summary>
public enum LongTermGoalStatus
{
    Draft,
    Active,
    Achieved,
    Suspended,
}

/// <summary>長期ゴールの変更履歴（版管理用）。</summary>
public sealed class GoalChangeRecord
{
    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.Now;
    public int FromVersion { get; set; }
    public int ToVersion { get; set; }
    public string Reason { get; set; } = string.Empty;
    /// <summary>承認者（上司役）。エージェントは自分で採用できない。</summary>
    public string ApprovedBy { get; set; } = string.Empty;
}

/// <summary>
/// 長期ゴール。版管理され、変更はエージェントの提案→上司役の承認でのみ行う。
/// </summary>
public sealed class LongTermGoal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>
    /// 完了条件（達成の定義）。ロードマップ生成時に併せて作られ、全ステップ完了時に
    /// この条件を満たすかで達成を判定する。旧 state.json では空（ロードマップ生成時に埋まる）。
    /// </summary>
    public List<string> CompletionCriteria { get; set; } = new();
    public int Version { get; set; } = 1;
    public LongTermGoalStatus Status { get; set; } = LongTermGoalStatus.Active;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<GoalChangeRecord> ChangeHistory { get; set; } = new();
}
