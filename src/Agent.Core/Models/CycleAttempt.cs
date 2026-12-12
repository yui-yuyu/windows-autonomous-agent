namespace Agent.Core.Models;

/// <summary>
/// 1回の「実行→方向確認」の試行記録。現行は1サイクル1試行で、サイクル報告に残す。
/// 旧形式（検証不合格→改善リトライ）の報告では複数試行と検証結果が残っている。
/// 旧 state.json には存在しないため、その場合は報告の Attempts が空になる。
/// </summary>
public sealed class CycleAttempt
{
    /// <summary>試行番号（1始まり）。</summary>
    public int AttemptNumber { get; set; }
    /// <summary>この試行の実行概要。</summary>
    public string ExecutionSummary { get; set; } = string.Empty;
    /// <summary>この試行で提示された証拠。</summary>
    public List<string> Evidence { get; set; } = new();
    /// <summary>この試行の方向確認の記録（Issue #30）。旧 state.json では null。</summary>
    public DirectionCheckRecord? DirectionCheck { get; set; }
    /// <summary>旧形式の自己検証の合否。新規試行では使わない。</summary>
    public bool VerificationPassed { get; set; }
    /// <summary>この試行の検証の判定メモ（不合格時は次の試行へのフィードバックになる）。</summary>
    public string VerificationNotes { get; set; } = string.Empty;
    /// <summary>
    /// この試行の検証の基準ごとの構造化判定。検証の見直し（判定の構造化）より前に
    /// 保存された旧 state.json では空（その場合は VerificationNotes の自由文を使う）。
    /// </summary>
    public List<VerificationItem> VerificationItems { get; set; } = new();
    /// <summary>
    /// 検証者の参考意見（基準を超える改善提案）。合否にも改善リトライの指示にも
    /// 使わない。報告に残し、上司とプランナーが見られるようにするための記録。
    /// </summary>
    public List<string> VerificationOpinions { get; set; } = new();
    /// <summary>
    /// 基準自体の曖昧さの指摘（判定とは分けて記録する。拡大解釈で不合格にする代わりに残す）。
    /// </summary>
    public List<string> VerificationAmbiguities { get; set; } = new();
    /// <summary>
    /// この試行の Execute 中に起きたツール呼び出しのトレース（ワーカーの動き）。
    /// 旧 state.json や、トレース未対応の実行では空になる。
    /// </summary>
    public List<AttemptStep> Steps { get; set; } = new();

    /// <summary>この試行で消費したトークン（入力）。実行／方向確認の合計。</summary>
    public long InputTokens { get; set; }
    /// <summary>この試行で消費したトークン（出力）。</summary>
    public long OutputTokens { get; set; }
    /// <summary>この試行で消費したトークン（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>この試行の入力のうちキャッシュから読まれたトークン。</summary>
    public long CachedReadTokens { get; set; }
    /// <summary>この試行の入力のうちキャッシュへ書かれたトークン。</summary>
    public long CacheWriteTokens { get; set; }
}
