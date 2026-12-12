namespace Agent.Core.Models;

// 旧形式（検証基準による合否判定、Issue #30 以前）の型群。
// 旧 state.json の報告・試行記録の読み込みと表示互換のためだけに残す。
// 新規の判定は DirectionCheck（方向確認）を使う。

/// <summary>検証基準1件に対する判定。</summary>
public enum VerificationVerdict
{
    /// <summary>基準を満たしていることが証拠から確認できた。</summary>
    Met,
    /// <summary>基準を満たしていない（不足・未達、または基準が定める範囲・上限の超過）。</summary>
    NotMet,
    /// <summary>証拠からは基準を満たすかどうか確認できない。</summary>
    Unconfirmable,
}

/// <summary>旧形式の検証基準1件分の構造化された判定（表示互換のためだけに残す）。</summary>
public sealed class VerificationItem
{
    /// <summary>判定対象の検証基準（実行前に固定された文面）。</summary>
    public string Criterion { get; set; } = string.Empty;
    public VerificationVerdict Verdict { get; set; }
    /// <summary>判定の根拠とした証拠（何を見てそう判断したか）。</summary>
    public string Evidence { get; set; } = string.Empty;
    /// <summary>満たさない／確認できない場合に、基準の範囲内で不足している分（旧形式）。</summary>
    public string Missing { get; set; } = string.Empty;
}

/// <summary>旧形式の検証判定の表示用ヘルパー（旧報告の表示互換のためだけに残す）。</summary>
public static class VerificationText
{
    /// <summary>判定の表示ラベル。</summary>
    public static string VerdictLabel(VerificationVerdict verdict) => verdict switch
    {
        VerificationVerdict.Met => "満たす",
        VerificationVerdict.NotMet => "満たさない",
        _ => "確認できない",
    };

}
