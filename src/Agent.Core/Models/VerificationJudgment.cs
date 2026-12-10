namespace Agent.Core.Models;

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

/// <summary>
/// 検証基準1件分の構造化された判定。検証者は「判定だけの役」であり、合否に使うのは
/// この基準ごとの判定だけに限る。基準を超える改善提案は VerificationItem ではなく
/// 参考意見（VerificationResult.Opinions）へ分離し、合否にも改善リトライの指示にも
/// 使わない。基準自体の曖昧さも判定とは分けて記録する（VerificationResult.Ambiguities）。
/// </summary>
public sealed class VerificationItem
{
    /// <summary>判定対象の検証基準（実行前に固定された文面）。</summary>
    public string Criterion { get; set; } = string.Empty;
    public VerificationVerdict Verdict { get; set; }
    /// <summary>判定の根拠とした証拠（何を見てそう判断したか）。</summary>
    public string Evidence { get; set; } = string.Empty;
    /// <summary>
    /// 満たさない／確認できない場合に、基準の範囲内で不足している分。
    /// 改善リトライの指示はこの不足分だけから組み立てる（参考意見は渡さない）。
    /// </summary>
    public string Missing { get; set; } = string.Empty;
}

/// <summary>検証判定の表示・組み立て用ヘルパー（検証者・エンジン・画面で共用する）。</summary>
public static class VerificationText
{
    /// <summary>判定の表示ラベル。</summary>
    public static string VerdictLabel(VerificationVerdict verdict) => verdict switch
    {
        VerificationVerdict.Met => "満たす",
        VerificationVerdict.NotMet => "満たさない",
        _ => "確認できない",
    };

    /// <summary>
    /// 構造化された判定から、人間とプランナーが読む検証メモ（要約文）を組み立てる。
    /// 参考意見と基準の曖昧さは「判定には使わない」ことを明記して併記する
    /// （報告に残し、上司とプランナーが見られるようにするため）。
    /// </summary>
    public static string ComposeNotes(
    IReadOnlyList<VerificationItem> items,
    IReadOnlyList<string>? opinions,
    IReadOnlyList<string>? ambiguities)
    {
        var lines = new List<string>();
        foreach (var item in items)
        {
            var line = $"基準「{item.Criterion}」: {VerdictLabel(item.Verdict)}";
            if (!string.IsNullOrWhiteSpace(item.Evidence))
            {
                line += $"（根拠: {item.Evidence}）";
            }
            if (item.Verdict != VerificationVerdict.Met
            && !string.IsNullOrWhiteSpace(item.Missing))
            {
                line += $" 不足分: {item.Missing}";
            }
            lines.Add(line);
        }
        if (ambiguities is { Count: > 0 })
        {
            lines.Add("【基準の曖昧さ（判定には使っていません）】");
            lines.AddRange(ambiguities
            .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => $"- {a}"));
        }
        if (opinions is { Count: > 0 })
        {
            lines.Add("【参考意見（合否・改善リトライには使いません）】");
            lines.AddRange(opinions
            .Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => $"- {o}"));
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 改善リトライの指示を組み立てる。使うのは「満たさない／確認できない」項目の
    /// 不足分だけであり、参考意見は決して含めない（意見が作業に変換されて範囲が
    /// 広がることを防ぐ）。構造化された判定が無い場合は fallbackNotes をそのまま返す。
    /// </summary>
    public static string BuildRetryFeedback(
    IReadOnlyList<VerificationItem>? items, string fallbackNotes)
    {
        if (items is null || items.Count == 0)
        {
            return fallbackNotes;
        }
        var failed = items.Where(i => i.Verdict != VerificationVerdict.Met).ToList();
        if (failed.Count == 0)
        {
            return fallbackNotes;
        }
        var lines = new List<string>
{
"次の基準が満たされていない（または証拠から確認できない）ため不合格でした。" +
"対応は各基準の範囲内で行い、不足分だけを解消してください。",
};
        foreach (var item in failed)
        {
            var line = $"- 基準「{item.Criterion}」: {VerdictLabel(item.Verdict)}";
            if (!string.IsNullOrWhiteSpace(item.Missing))
            {
                line += $" 不足分: {item.Missing}";
            }
            else if (!string.IsNullOrWhiteSpace(item.Evidence))
            {
                line += $"（根拠: {item.Evidence}）";
            }
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }
}
