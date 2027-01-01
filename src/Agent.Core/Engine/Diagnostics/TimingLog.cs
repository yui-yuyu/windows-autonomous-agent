using System.Text;
using System.Text.Json;
using Agent.Core.Engine.Serialization;
using Agent.Core.Models;

namespace Agent.Core.Engine.Diagnostics;

/// <summary>
/// 計測記録を集計しやすい JSONL ログへ追記する（Issue #42）。
/// 保存先はセッションログと同じフォルダの timing-yyyyMM.jsonl で、1行1呼び出し。
/// 保持は直近30日分のみ（新しい月のファイルを作るタイミングで古い分を掃除する）。
/// 書き込み失敗で作業を止めない（ベストエフォート）。
/// </summary>
internal static class TimingLog
{
    private static readonly object Gate = new();

    /// <summary>計測記録をまとめて追記する。失敗しても例外を投げない。</summary>
    public static void AppendAll(string? logDirectory, IReadOnlyList<ApiCallTiming> records)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || records.Count == 0)
        {
            return;
        }
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(logDirectory);
                var filePath = Path.Combine(
                    logDirectory, $"timing-{DateTimeOffset.Now:yyyyMM}.jsonl");
                var isNew = !File.Exists(filePath);
                var builder = new StringBuilder();
                foreach (var record in records)
                {
                    builder.AppendLine(JsonSerializer.Serialize(new
                    {
                        type = "api-call",
                        startedAt = record.StartedAt,
                        role = record.Role,
                        operation = record.Operation,
                        durationMs = Math.Round(record.DurationMilliseconds, 1),
                        inputTokens = record.InputTokens,
                        outputTokens = record.OutputTokens,
                        cachedReadTokens = record.CachedReadTokens,
                        cacheWriteTokens = record.CacheWriteTokens,
                        requestChars = record.RequestChars,
                        contextBreakdown = record.ContextBreakdown
                            .Select(p => new { label = p.Label, chars = p.Chars })
                            .ToList(),
                        isCompactionSummary = record.IsCompactionSummary,
                        error = record.Error,
                    }, JsonFormatting.ReadableOptions));
                }
                File.AppendAllText(filePath, builder.ToString(), new UTF8Encoding(false));
                if (isNew)
                {
                    CleanupOldLogs(logDirectory);
                }
            }
        }
        catch
        {
            // 計測ログの失敗で作業を止めない
        }
    }

    /// <summary>保持期間（30日）を過ぎた計測ログを削除する。失敗しても止めない。</summary>
    private static void CleanupOldLogs(string logDirectory)
    {
        try
        {
            var cutoff = DateTimeOffset.Now.AddDays(-30);
            foreach (var file in Directory.EnumerateFiles(logDirectory, "timing-*.jsonl"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // 掃除の失敗で本処理を止めない
        }
    }
}
