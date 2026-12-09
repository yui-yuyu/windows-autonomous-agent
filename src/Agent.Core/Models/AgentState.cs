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
    /// <summary>累計トークン消費（入力）。再起動後も状態ファイルから引き継ぐ。</summary>
    public long TotalInputTokens { get; set; }
    /// <summary>累計トークン消費（出力）。</summary>
    public long TotalOutputTokens { get; set; }
    /// <summary>累計トークン消費（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>累計のうちキャッシュから読まれたトークン（入力の内訳）。旧 state.json では 0。</summary>
    public long TotalCachedReadTokens { get; set; }
    /// <summary>累計のうちキャッシュへ書かれたトークン（入力の内訳）。旧 state.json では 0。</summary>
    public long TotalCacheWriteTokens { get; set; }
    /// <summary>前回の検証結果や教訓などの自由メモ。</summary>
    public List<string> Lessons { get; set; } = new();
    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.Now;
}
