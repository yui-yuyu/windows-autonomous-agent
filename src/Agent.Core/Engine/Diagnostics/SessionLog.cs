using System.Text;
using System.Text.Json;
using Agent.Core.Engine.Serialization;
using Agent.Core.Models;

namespace Agent.Core.Engine.Diagnostics;

/// <summary>セッションログの1レコード（HTTP 呼び出し単位）。ボディは JSON なら構造のまま埋め込む。</summary>
internal sealed record SessionLogEntry(
    DateTimeOffset Timestamp,
    // 計測（Issue #42）: 呼び出し開始時刻・LLM待ち時間・リクエスト本文の大きさと、
    // 本文中の指示文／ツール定義／入力の文字数（文脈内訳の材料）
    DateTimeOffset StartedAt,
    double DurationMilliseconds,
    long RequestChars,
    long InstructionsChars,
    long ToolsChars,
    long InputChars,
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

    // 日本語ボディをそのまま読めるよう、Unicode エスケープを避ける（共通オプション）
    private static readonly JsonSerializerOptions JsonOptions = JsonFormatting.ReadableOptions;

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

    /// <summary>
    /// 文脈圧縮の要約リクエストを検出するためのマーカー文字列。継続セッションの
    /// 呼び出し側（AgentCallExecutor）が、その役割の要約プロンプトに含まれる固有の
    /// 一節を Begin 直後に設定する。要約生成は CompactionProvider が裏側で行う
    /// 別リクエストであり、リクエストボディに要約プロンプトがそのまま含まれる
    /// ことがモック実測で裏付けられているため、この照合で発動を検出できる。
    /// 未設定（単発セッション等）では検出しない。
    /// </summary>
    public string? CompactionMarker { get; set; }

    /// <summary>このスコープ内で文脈圧縮（要約生成）が発動したか。</summary>
    public bool CompactionDetected { get; private set; }

    /// <summary>
    /// 要約生成呼び出しの usage。その入力トークン数は圧縮前の履歴量の目安になる。
    /// </summary>
    public TokenUsage? CompactionSummaryUsage { get; private set; }

    /// <summary>
    /// 圧縮後、最初に観測した本体呼び出しの入力トークン数（圧縮後の規模感の目安）。
    /// </summary>
    public long? PostCompactionInputTokens { get; private set; }

    private bool _compactionSummarySeen;

    /// <summary>このセッション内で観測した usage の合計（レスポンスボディから取得）。</summary>
    public TokenUsage TotalUsage { get; private set; } = TokenUsage.Zero;

    /// <summary>
    /// usage を取得できたレスポンスの件数。トランスポート層で記録するため、
    /// エージェント実行の裏側で走る文脈圧縮の要約呼び出しなど、応答 UsageDetails に
    /// 含まれない呼び出しも含まれる。usage 確定時に「スコープ内で複数応答があったか」
    /// の判定に使う（AgentCallExecutor の usage 確定 参照）。
    /// </summary>
    public int UsageResponseCount { get; private set; }

    private readonly List<ApiCallTiming> _timings = new();

    /// <summary>
    /// このスコープ内で観測した API 呼び出しごとの計測記録（Issue #42）。
    /// ランナーが実行後に取り出してイベント通知と計測ログ追記に使う。
    /// </summary>
    public IReadOnlyList<ApiCallTiming> Timings
    {
        get { lock (_gate) { return _timings.ToList(); } }
    }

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

    internal void Append(SessionLogEntry entry, string? rawRequestBody = null)
    {
        if (entry.Usage is not null)
        {
            TotalUsage = TotalUsage.Add(entry.Usage.Normalized());
            UsageResponseCount++;
        }
        var isCompactionSummary = ObserveCompaction(entry, rawRequestBody);
        RecordTiming(entry, isCompactionSummary);
        WriteLine(new
        {
            type = "http",
            timestamp = entry.Timestamp,
            startedAt = entry.StartedAt,
            durationMs = Math.Round(entry.DurationMilliseconds, 1),
            requestChars = entry.RequestChars,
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

    /// <summary>
    /// 文脈圧縮の発動を検出する。要約リクエスト（マーカーを含むリクエスト）が
    /// 流れたら発動とみなし、その usage を記録する。以後の最初の本体呼び出しの
    /// 入力トークン数を「圧縮後の規模感」として記録する。照合は切り詰め前の
    /// 生リクエストボディで行い（履歴が大きくてもプロンプトが末尾で切れない
    /// ようにする）、取れない場合は記録用ボディを読みやすい形へ再シリアライズ
    /// して照合する。
    /// </summary>
    /// <summary>要約リクエストだった場合は true を返す（計測記録の分類に使う）。</summary>
    private bool ObserveCompaction(SessionLogEntry entry, string? rawRequestBody)
    {
        if (CompactionMarker is not { Length: > 0 } marker)
        {
            return false;
        }
        var isSummaryRequest = rawRequestBody is not null
            ? rawRequestBody.Contains(marker, StringComparison.Ordinal)
            : entry.RequestBody is not null
              && JsonSerializer.Serialize(entry.RequestBody, JsonOptions)
                  .Contains(marker, StringComparison.Ordinal);
        if (isSummaryRequest)
        {
            if (!_compactionSummarySeen)
            {
                _compactionSummarySeen = true;
                CompactionDetected = true;
                CompactionSummaryUsage = entry.Usage;
            }
            return true;
        }
        if (_compactionSummarySeen && PostCompactionInputTokens is null && entry.Usage is not null)
        {
            PostCompactionInputTokens = entry.Usage.InputTokens;
        }
        return false;
    }

    /// <summary>
    /// API 呼び出し1回分の計測記録を作る（Issue #42）。文脈内訳は、リクエスト
    /// 本文から測った指示文／ツール定義／入力の文字数と、計測スコープへ申告
    /// された差し込み部品（状態スナップショット／目的／共有ナレッジ／
    /// スキル本文）を組み合わせる。セッション履歴は「入力全体 − 今回の
    /// プロンプト」で推定し、残差は「その他」として明示するため、内訳の
    /// 合計はリクエスト本文の文字数と一致する（部品の文字数自体は概算）。
    /// </summary>
    private void RecordTiming(SessionLogEntry entry, bool isCompactionSummary)
    {
        try
        {
            var scope = TimingScope.Current;
            var breakdown = new List<ContextPartSize>();
            void Add(string label, long chars)
            {
                if (chars > 0)
                {
                    breakdown.Add(new ContextPartSize { Label = label, Chars = chars });
                }
            }
            if (isCompactionSummary)
            {
                Add("文脈圧縮の要約依頼", entry.RequestChars);
            }
            else
            {
                var parts = scope?.PartsSnapshot()
                            ?? (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
                var promptChars = scope?.PromptChars ?? 0;
                var instructionParts = scope?.InstructionPartsSnapshot()
                    ?? (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
                var instructionPartsTotal = instructionParts.Values.Sum();
                Add(instructionParts.Count == 0 ? "指示文" : "指示文（スキル等を除く）",
                    Math.Max(0, entry.InstructionsChars - instructionPartsTotal));
                foreach (var (label, chars) in instructionParts.OrderByDescending(p => p.Value))
                {
                    Add(label, chars);
                }
                Add("ツール定義", entry.ToolsChars);
                // セッション履歴 = 入力全体から今回のプロンプト分を引いた残り（推定）
                Add("セッション履歴", Math.Max(0, entry.InputChars - promptChars));
                long partsTotal = 0;
                foreach (var (label, chars) in parts.OrderByDescending(p => p.Value))
                {
                    Add(label, chars);
                    partsTotal += chars;
                }
                Add("今回のプロンプト（その他）", Math.Max(0, promptChars - partsTotal));
                var accounted = breakdown.Sum(p => p.Chars);
                Add("その他（JSON構造等）", Math.Max(0, entry.RequestChars - accounted));
            }
            var usage = entry.Usage?.Normalized();
            var timing = new ApiCallTiming
            {
                Role = scope?.Role ?? _role,
                Operation = scope?.Operation ?? SessionName,
                StartedAt = entry.StartedAt,
                DurationMilliseconds = entry.DurationMilliseconds,
                InputTokens = usage?.InputTokens ?? 0,
                OutputTokens = usage?.OutputTokens ?? 0,
                CachedReadTokens = usage?.CachedReadTokens ?? 0,
                CacheWriteTokens = usage?.CacheWriteTokens ?? 0,
                RequestChars = entry.RequestChars,
                ContextBreakdown = breakdown,
                IsCompactionSummary = isCompactionSummary,
                Error = entry.Error,
            };
            lock (_gate)
            {
                _timings.Add(timing);
            }
        }
        catch
        {
            // 計測の失敗で呼び出し側を失敗させない
        }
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
