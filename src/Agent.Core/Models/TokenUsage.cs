namespace Agent.Core.Models;

/// <summary>
/// トークン使用量（入力／出力／合計＋キャッシュ内訳）。Responses API の usage に対応する。
/// キャッシュリード（cached_tokens）とキャッシュライト（cache_write_tokens）は
/// ともに入力トークンの内訳で、GPT-6 系では課金単価が異なるため別枠で追う。
/// 合計が与えられない応答では 入力＋出力 で補う。
/// </summary>
public sealed record TokenUsage(
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    long CachedReadTokens = 0,
    long CacheWriteTokens = 0)
{
    public static TokenUsage Zero { get; } = new(0, 0, 0);

    /// <summary>合計が 0 以下なら 入力＋出力 を合計として返すよう正規化する。</summary>
    public TokenUsage Normalized() =>
        TotalTokens > 0 ? this : this with { TotalTokens = InputTokens + OutputTokens };

    public TokenUsage Add(TokenUsage other) => new(
        InputTokens + other.InputTokens,
        OutputTokens + other.OutputTokens,
        TotalTokens + other.TotalTokens,
        CachedReadTokens + other.CachedReadTokens,
        CacheWriteTokens + other.CacheWriteTokens);

    /// <summary>
    /// キャッシュ内訳が未取得（0）の項目だけを fallback の値で補う。
    /// MAF の UsageDetails にはキャッシュライトが載らない場合があるため、
    /// レスポンスボディから拾った値で穴埋めする用途。
    /// </summary>
    public TokenUsage FillCacheFrom(TokenUsage fallback) => this with
    {
        CachedReadTokens = CachedReadTokens > 0 ? CachedReadTokens : fallback.CachedReadTokens,
        CacheWriteTokens = CacheWriteTokens > 0 ? CacheWriteTokens : fallback.CacheWriteTokens,
    };
}
