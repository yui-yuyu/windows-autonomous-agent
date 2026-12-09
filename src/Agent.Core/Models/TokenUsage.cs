namespace Agent.Core.Models;

/// <summary>
/// トークン使用量（入力／出力／合計）。Responses API の usage に対応する。
/// 合計が与えられない応答では 入力＋出力 で補う。
/// </summary>
public sealed record TokenUsage(long InputTokens, long OutputTokens, long TotalTokens)
{
    public static TokenUsage Zero { get; } = new(0, 0, 0);

    /// <summary>合計が 0 以下なら 入力＋出力 を合計として返すよう正規化する。</summary>
    public TokenUsage Normalized() =>
        TotalTokens > 0 ? this : this with { TotalTokens = InputTokens + OutputTokens };

    public TokenUsage Add(TokenUsage other) => new(
        InputTokens + other.InputTokens,
        OutputTokens + other.OutputTokens,
        TotalTokens + other.TotalTokens);
}
