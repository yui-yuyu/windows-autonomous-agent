namespace Agent.Core.Models;

/// <summary>
/// 差し込み文脈の内訳1件（ラベルと文字数）。プロンプト肥大化の切り分け用に、
/// リクエスト本文を「指示文／ツール定義／セッション履歴／状態スナップショット／
/// 目的／共有ナレッジ／スキル本文／今回のプロンプト（その他）」等へ分けて数える。
/// 文字数は JSON エスケープ等の影響を受けるため概算であり、内訳の合計は
/// リクエスト本文の文字数と概ね一致する（残差は「その他」として明示する）。
/// </summary>
public sealed class ContextPartSize
{
    public string Label { get; set; } = string.Empty;
    public long Chars { get; set; }
}

/// <summary>
/// API 呼び出し1回分の計測記録（Issue #42）。実行が遅いときに、どの役割・
/// フェーズの LLM 待ちが長いのか、入力が何で膨らんでいるのかを切り分けるため、
/// HTTP 呼び出しごとに所要時間・トークン・リクエスト本文の大きさと文脈内訳を残す。
/// フェーズ記録（PhaseRecord.ApiCalls）へ添付されて state.json に保存され、
/// 同じ内容が集計しやすい JSONL ログ（logs/timing-*.jsonl）にも追記される。
/// この記録より前に保存された旧 state.json の報告では空になる。
/// </summary>
public sealed class ApiCallTiming
{
    /// <summary>担当の役割（例: プランナー／ワーカー／検証者／窓口／整理役）。</summary>
    public string Role { get; set; } = string.Empty;
    /// <summary>操作・フェーズの種別（例: 提案／実行／方向確認／窓口チャット）。</summary>
    public string Operation { get; set; } = string.Empty;
    /// <summary>呼び出し開始時刻。</summary>
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>LLM 待ち時間（HTTP 呼び出しの所要時間、ミリ秒）。ツール実行時間は含まない。</summary>
    public double DurationMilliseconds { get; set; }
    /// <summary>入力トークン（キャッシュ分を含む）。usage が取れなければ 0。</summary>
    public long InputTokens { get; set; }
    /// <summary>出力トークン。usage が取れなければ 0。</summary>
    public long OutputTokens { get; set; }
    /// <summary>入力のうちキャッシュから読まれたトークン。</summary>
    public long CachedReadTokens { get; set; }
    /// <summary>入力のうちキャッシュへ書かれたトークン。</summary>
    public long CacheWriteTokens { get; set; }
    /// <summary>リクエスト本文の大きさ（文字数）。</summary>
    public long RequestChars { get; set; }
    /// <summary>文脈内訳（ラベルごとの文字数）。合計は RequestChars と概ね一致する。</summary>
    public List<ContextPartSize> ContextBreakdown { get; set; } = new();
    /// <summary>文脈圧縮の要約生成呼び出しか（本体呼び出しと分けて見るため）。</summary>
    public bool IsCompactionSummary { get; set; }
    /// <summary>呼び出しが失敗した場合のエラー要約。成功時は null。</summary>
    public string? Error { get; set; }
}

/// <summary>役割別の計測集計（平均・最大）。画面の計測サマリーと集計確認に使う。</summary>
public sealed record RoleTimingSummary(
    string Role,
    int CallCount,
    double AverageDurationMilliseconds,
    double MaxDurationMilliseconds,
    double AverageInputTokens,
    double AverageRequestChars);

/// <summary>計測記録の集計ヘルパー。</summary>
public static class TimingSummary
{
    /// <summary>役割ごとに、呼び出し回数と所要時間の平均・最大、入力の平均を集計する。</summary>
    public static IReadOnlyList<RoleTimingSummary> AggregateByRole(
        IEnumerable<ApiCallTiming> records) =>
        records
            .GroupBy(r => r.Role)
            .Select(g => new RoleTimingSummary(
                g.Key,
                g.Count(),
                g.Average(r => r.DurationMilliseconds),
                g.Max(r => r.DurationMilliseconds),
                g.Average(r => (double)r.InputTokens),
                g.Average(r => (double)r.RequestChars)))
            .OrderByDescending(s => s.AverageDurationMilliseconds)
            .ToList();
}
