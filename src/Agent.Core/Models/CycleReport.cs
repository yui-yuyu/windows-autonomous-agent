namespace Agent.Core.Models;

/// <summary>
/// サイクル報告（短期ゴール完了ごとに1枚）。
/// 完了内容／方向確認と証拠／長期ゴールへの進捗／次の短期ゴール案／（あれば）長期ゴール変更提案。
/// </summary>
public sealed class CycleReport
{
    public int CycleNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public string ShortTermGoalTitle { get; set; } = string.Empty;
    /// <summary>対象の短期ゴールの Id（やり直し時に同じゴールを引くため）。旧 state.json では null。</summary>
    public string? ShortTermGoalId { get; set; }
    public ShortTermGoalStatus Outcome { get; set; }
    /// <summary>完了内容（ワーカーの作業概要）。</summary>
    public string CompletedSummary { get; set; } = string.Empty;
    /// <summary>
    /// プランナーによる窓口への申し送り（Issue #36）。ロードマップ評価時に、
    /// 与えられたゴールと目的に照らして書く依頼者向け報告（分かったことの要点、
    /// 成果物ファイルのパス、次にやること）。達成サイクルでは配達文の本文になり、
    /// 窓口ツールとスナップショットでも作業概要より優先して見せる。全文を渡し、
    /// 切り詰めない。旧 state.json や評価が無かったサイクルでは null で、
    /// その場合は作業概要（CompletedSummary）で代用する。
    /// </summary>
    public string? FrontDeskHandover { get; set; }
    /// <summary>成果物の所在・証拠。</summary>
    public List<string> VerificationEvidence { get; set; } = new();
    /// <summary>
    /// 検証者による方向確認の記録（Issue #30）。軌道上／軽微な逸脱／重大な逸脱。
    /// この記録より前に保存された旧 state.json の報告では null で、その場合は
    /// 旧形式の検証結果（VerificationPassed 等）を表示する。
    /// </summary>
    public DirectionCheckRecord? DirectionCheck { get; set; }
    /// <summary>旧形式（検証基準による合否判定）の合格フラグ。新規報告では使わない。</summary>
    public bool VerificationPassed { get; set; }
    /// <summary>旧形式の自己検証の判定メモ。新規報告では使わない。</summary>
    public string VerificationNotes { get; set; } = string.Empty;
    /// <summary>
    /// 自己検証の基準ごとの構造化判定（最終試行のもの）。検証の見直しより前に保存された
    /// 旧 state.json では空（その場合は VerificationNotes の自由文を表示する）。
    /// </summary>
    public List<VerificationItem> VerificationItems { get; set; } = new();
    /// <summary>
    /// 検証者の参考意見（最終試行のもの）。合否・改善リトライには使わない参考情報として
    /// 報告に残す。
    /// </summary>
    public List<string> VerificationOpinions { get; set; } = new();
    /// <summary>基準自体の曖昧さの指摘（最終試行のもの。判定とは分けて記録する）。</summary>
    public List<string> VerificationAmbiguities { get; set; } = new();
    /// <summary>
    /// 試行履歴（実行→方向確認）。現行は1サイクル1試行で、旧形式の報告では複数件ありうる。
    /// 旧 state.json では空。
    /// </summary>
    public List<CycleAttempt> Attempts { get; set; } = new();
    /// <summary>
    /// ゴールの実現可能性の申告→プランナー判断の記録（Issue #27、#30 で再定義）。
    /// 申告が無かったサイクルや、この記録より前に保存された旧 state.json では空。
    /// </summary>
    public List<CriteriaFeasibilityRecord> CriteriaFeasibilityRecords { get; set; } = new();
    /// <summary>
    /// フェーズ記録（現状把握・ロードマップ生成・提案・実行・検証・振り返り等の作業単位の
    /// 記録とトークン消費）。フェーズ記録の導入前に保存された旧 state.json の報告では空で、
    /// その場合の画面表示は従来の試行表示にフォールバックする。
    /// </summary>
    public List<PhaseRecord> Phases { get; set; } = new();
    /// <summary>長期ゴールへの進捗メモ。</summary>
    public string ProgressNote { get; set; } = string.Empty;
    /// <summary>紐づくロードマップステップの Id。旧 state.json やロードマップ無しでは null。</summary>
    public string? RoadmapStepId { get; set; }
    /// <summary>紐づくロードマップステップのタイトル（表示用）。なければ null。</summary>
    public string? RoadmapStepTitle { get; set; }
    /// <summary>
    /// このサイクル時点のロードマップ進捗とステップ評価のメモ。
    /// ロードマップが無い、または旧 state.json の報告では null。
    /// </summary>
    public string? RoadmapNote { get; set; }
    /// <summary>このサイクルで長期ゴールが達成（Achieved）に遷移したか。</summary>
    public bool LongTermGoalAchieved { get; set; }
    /// <summary>
    /// 定時実行の実行回（第N回。Issue #32）。通常のサイクルや旧 state.json では null。
    /// 定時実行であることと実行回・発火時刻を報告詳細とゴールツリーで示すために刻む。
    /// </summary>
    public int? ScheduleRunNumber { get; set; }
    /// <summary>定時実行の予定時刻（発火時刻）。通常のサイクルでは null。</summary>
    public DateTimeOffset? ScheduleScheduledFor { get; set; }
    /// <summary>
    /// このサイクルで停滞検知（Issue #37）が発動したか。同じロードマップステップで
    /// 完了ステップ数が増えないまま閾値サイクル回ったため、確認待ちへ回した報告。
    /// 上司役の応答で停滞カウンタをリセットする判定にも使う。旧 state.json では false。
    /// </summary>
    public bool StagnationDetected { get; set; }
    /// <summary>次の短期ゴール案。</summary>
    public string NextProposal { get; set; } = string.Empty;
    /// <summary>長期ゴールの変更提案（根拠付き）。なければ null。</summary>
    public string? LongTermGoalChangeProposal { get; set; }
    /// <summary>変更提案が採用された場合の新しい長期ゴールのタイトル。なければ null。</summary>
    public string? ProposedGoalTitle { get; set; }
    /// <summary>変更提案が採用された場合の新しい長期ゴールの説明。なければ null。</summary>
    public string? ProposedGoalDescription { get; set; }
    /// <summary>上司役の応答履歴（確認型事項への回答）。</summary>
    public List<SupervisorResponseRecord> SupervisorResponses { get; set; } = new();
    /// <summary>
    /// このサイクルに対する上司の介入の記録（窓口の中止など）。なければ null。
    /// 中止されたサイクルでは中止理由が入る。
    /// </summary>
    public string? InterventionNote { get; set; }
    /// <summary>上司役の確認が必要な理由（確認型事項）。なければ null＝報告のみで進行可。</summary>
    public string? EscalationReason { get; set; }
    /// <summary>自己完結で閉じた場合に「相談しなかった理由」を1行残す。</summary>
    public string? NoEscalationReason { get; set; }

    /// <summary>このサイクルで消費したトークン（入力）。提案／実行／方向確認等の合計。</summary>
    public long InputTokens { get; set; }
    /// <summary>このサイクルで消費したトークン（出力）。</summary>
    public long OutputTokens { get; set; }
    /// <summary>このサイクルで消費したトークン（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>このサイクルの入力のうちキャッシュから読まれたトークン（入力の内訳）。</summary>
    public long CachedReadTokens { get; set; }
    /// <summary>このサイクルの入力のうちキャッシュへ書かれたトークン（入力の内訳）。</summary>
    public long CacheWriteTokens { get; set; }

    public bool NeedsSupervisorAttention => EscalationReason is not null;
}
