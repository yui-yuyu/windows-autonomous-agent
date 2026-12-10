using System.Text;
using System.Text.Json;
using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>セッションログの1レコード（HTTP 呼び出し単位）。ボディは JSON なら構造のまま埋め込む。</summary>
internal sealed record SessionLogEntry(
    DateTimeOffset Timestamp,
    string Session,
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> RequestHeaders,
    object? RequestBody,
    int Status,
    string? ReasonPhrase,
    IReadOnlyDictionary<string, string> ResponseHeaders,
    object? ResponseBody,
    TokenUsage? Usage,
    string? Error);

/// <summary>
/// 会話セッション（Propose／Execute／Verify の各エージェント実行）単位のセッションログ。
/// 1セッション = 1ファイル（%AppData%/WindowsAutonomousAgent/logs/session-&lt;日時&gt;-&lt;種別&gt;-&lt;乱数&gt;.jsonl）。
/// HTTP パイプライン層（SessionLogPolicy）が、現在のセッション（AsyncLocal）へ
/// 実際に流れたリクエスト／レスポンスを JSON Lines で追記する。
/// ヘッダのマスキングは SessionLogPolicy 側で行い、ここには渡らない前提。
/// 保持は直近30日分のみで、セッション開始時に古いファイルを掃除する。
/// </summary>
internal sealed class SessionLog : IDisposable
{
    private static readonly AsyncLocal<SessionLog?> CurrentScope = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 日本語ボディをそのまま読めるよう、Unicode エスケープを避ける
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SessionLog? _previous;
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private readonly string _role;

    private SessionLog(string filePath, string sessionName, string role, string? model)
    {
        FilePath = filePath;
        SessionName = sessionName;
        _role = role;
        _previous = CurrentScope.Value;
        _writer = new StreamWriter(
            new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        WriteLine(new
        {
            type = "session-start",
            timestamp = DateTimeOffset.Now,
            session = sessionName,
            role,
            model,
        });
        CurrentScope.Value = this;
    }

    public string FilePath { get; }
    public string SessionName { get; }

    /// <summary>このセッション内で観測した usage の合計（レスポンスボディから取得）。</summary>
    public TokenUsage TotalUsage { get; private set; } = TokenUsage.Zero;

    /// <summary>
    /// usage を取得できたレスポンスの件数。トランスポート層で記録するため、
    /// エージェント実行の裏側で走る文脈圧縮の要約呼び出しなど、応答 UsageDetails に
    /// 含まれない呼び出しも含まれる。usage 確定時に「スコープ内で複数応答があったか」
    /// の判定に使う（MafAgentRunner.ResolveUsage 参照）。
    /// </summary>
    public int UsageResponseCount { get; private set; }

    /// <summary>現在実行中のセッション。無ければ null（ダミーランナー時など）。</summary>
    internal static SessionLog? Current => CurrentScope.Value;

    /// <summary>セッションを開始し、ログファイルを開く。古いログの掃除もここで行う。</summary>
    public static SessionLog Begin(
        string logDirectory, string sessionName, string role, string? model)
    {
        Directory.CreateDirectory(logDirectory);
        CleanupOldLogs(logDirectory);
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var filePath = Path.Combine(logDirectory, $"session-{timestamp}-{sessionName}-{suffix}.jsonl");
        return new SessionLog(filePath, sessionName, role, model);
    }

    internal void Append(SessionLogEntry entry)
    {
        if (entry.Usage is not null)
        {
            TotalUsage = TotalUsage.Add(entry.Usage.Normalized());
            UsageResponseCount++;
        }
        WriteLine(new
        {
            type = "http",
            timestamp = entry.Timestamp,
            session = entry.Session,
            role = _role,
            request = new
            {
                method = entry.Method,
                url = entry.Url,
                headers = entry.RequestHeaders,
                body = entry.RequestBody,
            },
            response = entry.Error is null
                ? (object)new
                {
                    status = entry.Status,
                    reason = entry.ReasonPhrase,
                    headers = entry.ResponseHeaders,
                    body = entry.ResponseBody,
                }
                : new { error = entry.Error },
            usage = entry.Usage is null
                ? null
                : (object)new
                {
                    inputTokens = entry.Usage.InputTokens,
                    outputTokens = entry.Usage.OutputTokens,
                    totalTokens = entry.Usage.TotalTokens,
                    cachedReadTokens = entry.Usage.CachedReadTokens,
                    cacheWriteTokens = entry.Usage.CacheWriteTokens,
                },
        });
    }

    private void WriteLine(object record)
    {
        var line = JsonSerializer.Serialize(record, JsonOptions);
        lock (_gate)
        {
            _writer.WriteLine(line);
        }
    }

    /// <summary>保持期間（30日）を過ぎたセッションログを削除する。失敗してもセッションは止めない。</summary>
    private static void CleanupOldLogs(string logDirectory)
    {
        try
        {
            var cutoff = DateTimeOffset.Now.AddDays(-30);
            foreach (var file in Directory.EnumerateFiles(logDirectory, "session-*.jsonl"))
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

    public void Dispose()
    {
        if (CurrentScope.Value == this)
        {
            CurrentScope.Value = _previous;
        }
        lock (_gate)
        {
            _writer.Dispose();
        }
    }
}
