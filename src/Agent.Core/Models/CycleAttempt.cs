namespace Agent.Core.Models;

/// <summary>
/// 1回の「実行→方向確認」の試行記録。現行は1サイクル1試行で、サイクル報告に残す。
/// </summary>
public sealed class CycleAttempt
{
    /// <summary>試行番号（1始まり）。</summary>
    public int AttemptNumber { get; set; }
    /// <summary>この試行の実行概要。</summary>
    public string ExecutionSummary { get; set; } = string.Empty;
    /// <summary>この試行で提示された証拠。</summary>
    public List<string> Evidence { get; set; } = new();
    /// <summary>この試行の方向確認の記録（Issue #30）。実現可能性の確認で終了した場合は null。</summary>
    public DirectionCheckRecord? DirectionCheck { get; set; }
    /// <summary>
    /// この試行の Execute 中に起きたツール呼び出しのトレース（ワーカーの動き）。
    /// トレース未対応の実行では空になる。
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
