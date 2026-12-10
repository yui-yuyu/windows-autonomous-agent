namespace Agent.Core.Models;

/// <summary>文脈圧縮が発生した継続セッションの役割。</summary>
public enum CompactionRole
{
    Planner,
    Worker,
    FrontDesk,
}

/// <summary>
/// 文脈圧縮（CompactionProvider の要約圧縮）が発動した記録。継続セッション
/// （プランナー／ワーカー／窓口）の呼び出し中に検出され、状態へ残して
/// ゴールツリーや報告詳細で「いつ・どの役割で圧縮が起きたか」を見えるようにする。
/// SummaryInputTokens は要約生成呼び出しの入力トークン数で、圧縮前の履歴量の
/// 目安になる。PostCompactionInputTokens は圧縮後最初の本体呼び出しの入力
/// トークン数で、圧縮後の規模感の目安になる（取得できない場合は null）。
/// 旧 state.json には存在しないため、その場合は空の記録になる。
/// </summary>
public sealed class CompactionEvent
{
    public CompactionRole Role { get; set; }
    /// <summary>発生したサイクル番号。サイクル外（待機中の窓口チャット等）では 0。</summary>
    public int CycleNumber { get; set; }
    /// <summary>ワーカーの場合は発生した試行番号。それ以外は null。</summary>
    public int? AttemptNumber { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.Now;
    /// <summary>要約生成呼び出しの入力トークン数（≒圧縮前の履歴量）。</summary>
    public long? SummaryInputTokens { get; set; }
    /// <summary>圧縮後最初の本体呼び出しの入力トークン数（≒圧縮後の履歴量）。</summary>
    public long? PostCompactionInputTokens { get; set; }
}

/// <summary>
/// 試行のステップ列の先頭に置く「文脈圧縮」マーカー行の組み立て。
/// 圧縮は呼び出しの冒頭で起きるため、ワーカーではその試行のステップ列の
/// 先頭にマーカーを置き、ツール呼び出しの並びの中で圧縮が分かるようにする。
/// 画面側は ToolName でマーカーを判別し、連番なしで表示する。
/// </summary>
public static class CompactionMarker
{
    /// <summary>マーカー行のツール名（判別用）。</summary>
    public const string ToolName = "文脈圧縮";

    /// <summary>マーカー行かどうか。</summary>
    public static bool IsMarker(AttemptStep step) => step.ToolName == ToolName;

    /// <summary>マーカー行の要約文（圧縮前後の規模感を含む）。</summary>
    public static string BuildSummary(long? summaryInputTokens, long? postCompactionInputTokens)
    {
        var before = summaryInputTokens is { } b ? $"要約前の履歴 約{b:N0}トークン" : "要約前の履歴量は不明";
        var after = postCompactionInputTokens is { } a ? $"圧縮後の入力 約{a:N0}トークン" : "圧縮後の入力は不明";
        return $"文脈を要約圧縮しました（{before} → {after}）";
    }

    /// <summary>ステップ列の先頭に置くマーカー行を作る（連番は 0＝マーカー扱い）。</summary>
    public static AttemptStep CreateStep(long? summaryInputTokens, long? postCompactionInputTokens) =>
        new()
        {
            Sequence = 0,
            ToolName = ToolName,
            ArgumentsSummary = string.Empty,
            ResultSummary = BuildSummary(summaryInputTokens, postCompactionInputTokens),
            Succeeded = true,
            StartedAt = DateTimeOffset.Now,
            DurationMilliseconds = 0,
        };
}
