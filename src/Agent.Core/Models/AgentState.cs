namespace Agent.Core.Models;

/// <summary>
/// 状態ファイル用DTO。%AppData% 配下にJSONで保存し、終了・クラッシュ後も再開できるようにする。
/// </summary>
public sealed class AgentState
{
    public LongTermGoal? CurrentGoal { get; set; }
    public List<ShortTermGoal> ShortTermGoals { get; set; } = new();
    public List<BacklogItem> Backlog { get; set; } = new();
    public List<CycleReport> Reports { get; set; } = new();
    public int CycleCount { get; set; }
    /// <summary>前回の検証結果や教訓などの自由メモ。</summary>
    public List<string> Lessons { get; set; } = new();
    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.Now;
}
