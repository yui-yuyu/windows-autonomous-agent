namespace Agent.Core.Models;

/// <summary>
/// 状態ファイル用DTO。%AppData% 配下にJSONで保存し、終了・クラッシュ後も再開できるようにする。
/// </summary>
public sealed class AgentState
{
    public LongTermGoal? CurrentGoal { get; set; }
    /// <summary>
    /// 現在の長期ゴールに紐づくロードマップ。旧 state.json では null で、
    /// その場合は次サイクル開始時に生成される。ゴールの版が上がったら作り直す。
    /// </summary>
    public Roadmap? Roadmap { get; set; }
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
    /// <summary>
    /// 確認待ち中の報告のサイクル番号。null でなければ上司役の応答待ちで停止中。
    /// 状態ファイルに保存されるため、再起動後も確認待ちが維持される。旧 state.json では null。
    /// </summary>
    public int? PendingAttentionCycleNumber { get; set; }
    /// <summary>やり直し指定された短期ゴールの Id。次サイクルで同じゴールを再実行する。旧 state.json では null。</summary>
    public string? PendingRetryGoalId { get; set; }
    /// <summary>前回の検証結果や教訓などの自由メモ。</summary>
    public List<string> Lessons { get; set; } = new();
    /// <summary>
    /// 窓口チャットの会話履歴。再起動後も画面に残るよう状態に保存する。
    /// 件数上限つき（FrontDeskService が古いものから落とす）。旧 state.json では空。
    /// </summary>
    public List<ChatMessageRecord> ChatHistory { get; set; } = new();
    /// <summary>
    /// 上司役の自由文の指示（窓口チャット経由で記録）。プランナーが提案時に参照する。
    /// 旧 state.json では空。
    /// </summary>
    public List<SupervisorInstruction> SupervisorInstructions { get; set; } = new();
    /// <summary>
    /// 上司の介入履歴（窓口のツール呼び出し：指示の差し込み・中止・一時停止/再開・確認応答）。
    /// 報告とゴールツリーで「上司の介入」として表示する。旧 state.json では空。
    /// </summary>
    public List<SupervisorIntervention> Interventions { get; set; } = new();
    /// <summary>
    /// 文脈圧縮（要約圧縮）が発動した記録。継続セッション（プランナー／ワーカー／窓口）の
    /// 呼び出し中に検出され、ゴールツリーと報告詳細で圧縮の発生を見えるようにする。
    /// 件数上限つき（エンジンが古いものから落とす）。旧 state.json では空。
    /// </summary>
    public List<CompactionEvent> CompactionEvents { get; set; } = new();
    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.Now;
}
