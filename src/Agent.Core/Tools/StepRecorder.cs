using System.Diagnostics;
using Agent.Core.Models;

namespace Agent.Core.Tools;

/// <summary>
/// Execute セッション中のツール呼び出しを AttemptStep として記録するレコーダ。
/// ファイルツール／CLI ツールのホストが呼び出しをこのレコーダ経由で実行し、
/// WorkerResponseParser が実行後にまとめて ExecutionResult へ載せる。
/// state.json の肥大化を防ぐため、要約は <see cref="MaxSummaryLength"/> 字で切り詰め、
/// 1試行あたりの記録件数も <see cref="MaxStepsPerAttempt"/> 件で打ち切る。
/// ツール呼び出しが並行しうるため、記録はロックで直列化する。
/// </summary>
public sealed class StepRecorder
{
    /// <summary>引数・結果の要約の最大長（文字数）。</summary>
    public const int MaxSummaryLength = 300;

    /// <summary>1試行あたりの最大記録件数。これを超えた分は記録しない（上限到達を示す1件だけ残す）。</summary>
    public const int MaxStepsPerAttempt = 200;

    private readonly object _gate = new();
    private readonly List<AttemptStep> _steps = new();
    private bool _overflowNoted;

    /// <summary>
    /// ステップが1件記録されるたびに呼ばれる任意のコールバック（画面のライブ更新用）。
    /// 上限到達を示す注記ステップでは呼ばれない。購読側の例外は飲み込み、
    /// ツール呼び出し本体を止めることはない。
    /// </summary>
    public Action<AttemptStep>? StepRecorded { get; set; }

    /// <summary>
    /// 新しい試行のために記録をリセットする。ワーカーの継続セッションでは
    /// ツールがレコーダへの参照を保持したまま試行をまたぐため、試行の開始時に
    /// 前の試行の記録を消してから使い直す（試行は逐次実行される前提）。
    /// </summary>
    public void BeginNewAttempt()
    {
        lock (_gate)
        {
            _steps.Clear();
            _overflowNoted = false;
        }
    }

    /// <summary>記録済みステップのスナップショット。</summary>
    public IReadOnlyList<AttemptStep> Steps
    {
        get
        {
            lock (_gate)
            {
                return _steps.ToList();
            }
        }
    }

    /// <summary>
    /// 非同期のツール呼び出しを実行し、結果（または例外）をステップとして記録する。
    /// 例外は記録したうえでそのまま再送出する（呼び出し側の従来動作を変えない）。
    /// </summary>
    public async Task<T> RecordAsync<T>(
        string toolName, string argumentsSummary, Func<Task<T>> action, Func<T, string> resultSummary,
        Func<T, bool>? successWhen = null)
    {
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await action();
            stopwatch.Stop();
            Add(toolName, argumentsSummary, Summarize(resultSummary(result)),
                succeeded: successWhen?.Invoke(result) ?? true, startedAt, stopwatch.Elapsed);
            return result;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            Add(toolName, argumentsSummary, Summarize($"エラー: {ex.GetType().Name}: {ex.Message}"),
                succeeded: false, startedAt, stopwatch.Elapsed);
            throw;
        }
    }

    /// <summary>同期のツール呼び出し版（file_list 用）。</summary>
    public T Record<T>(
        string toolName, string argumentsSummary, Func<T> action, Func<T, string> resultSummary) =>
        RecordAsync(toolName, argumentsSummary, () => Task.FromResult(action()), resultSummary)
            .GetAwaiter().GetResult();

    private void Add(
        string toolName, string argumentsSummary, string resultSummary,
        bool succeeded, DateTimeOffset startedAt, TimeSpan duration)
    {
        AttemptStep step;
        lock (_gate)
        {
            if (_steps.Count >= MaxStepsPerAttempt)
            {
                if (!_overflowNoted)
                {
                    _overflowNoted = true;
                    _steps.Add(new AttemptStep
                    {
                        Sequence = _steps.Count + 1,
                        ToolName = "（記録上限）",
                        ArgumentsSummary = string.Empty,
                        ResultSummary = $"ステップ数が上限 {MaxStepsPerAttempt} 件に達したため、以降の呼び出しは記録していません。",
                        Succeeded = true,
                        StartedAt = startedAt,
                        DurationMilliseconds = 0,
                    });
                }
                return;
            }
            step = new AttemptStep
            {
                Sequence = _steps.Count + 1,
                ToolName = toolName,
                ArgumentsSummary = argumentsSummary,
                ResultSummary = resultSummary,
                Succeeded = succeeded,
                StartedAt = startedAt,
                DurationMilliseconds = duration.TotalMilliseconds,
            };
            _steps.Add(step);
        }
        // ライブ更新用の通知はロックの外で、購読側の例外を飲み込んで行う
        try
        {
            StepRecorded?.Invoke(step);
        }
        catch
        {
            // 通知の失敗でツール呼び出しを止めない
        }
    }

    /// <summary>要約向けに改行を潰し、最大長で切り詰める。</summary>
    public static string Summarize(string? text, int maxLength = MaxSummaryLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（なし）";
        }
        var flat = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= maxLength ? flat : flat[..maxLength] + "…";
    }
}
