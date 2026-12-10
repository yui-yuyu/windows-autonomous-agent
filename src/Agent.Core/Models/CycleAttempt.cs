namespace Agent.Core.Models;

/// <summary>
/// 1回の「実行→自己検証」の試行記録。検証不合格時に指摘をフィードバックして
/// 改善・再実行するループ（検証フィードバックループ）の履歴として、サイクル報告に残す。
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
    /// <summary>この試行の自己検証が合格したか。</summary>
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

    /// <summary>この試行で消費したトークン（入力）。Execute／Verify の合計。</summary>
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
