using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// エージェント呼び出しの観測先（Issue #53 続き）。計測記録・usage・
/// 圧縮検出・ナレッジ配布・ステップ記録・窓口ツール呼び出し・診断通知と
/// いった、実働そのものではない途中経過の通知をここへ集約し、組み立て側
/// から注入する。ランナーは通知先の実体（画面イベント、計測ログファイル、
/// テスト用の記録等）を知らない。
/// 通知はベストエフォートであり、観測先の例外で実行を止めないよう、
/// 呼び出し側は安全化ラッパー（SafeAgentCallObserver）を通す。
/// </summary>
public interface IAgentCallObserver
{
    /// <summary>継続セッションの診断通知（復元失敗、エラー時の無効化等）。</summary>
    void OnDiagnosticLog(string message);

    /// <summary>Execute 中にツール呼び出しが1件記録された。</summary>
    void OnStepRecorded(AttemptStep step);

    /// <summary>API 呼び出しが1回終わり、usage が確定した。</summary>
    void OnApiCallCompleted(TokenUsage usage);

    /// <summary>
    /// API 呼び出しの計測記録が確定した（Issue #42）。1回の実行で複数
    /// 呼び出し（ツール往復・圧縮の要約呼び出し等）があった場合はまとめて渡す。
    /// </summary>
    void OnApiCallMeasured(IReadOnlyList<ApiCallTiming> timings);

    /// <summary>継続セッションの呼び出し中に文脈圧縮が発動した。</summary>
    void OnCompactionDetected(CompactionDetectedInfo info);

    /// <summary>役割へ共有ナレッジが配布された（Issue #25）。</summary>
    void OnKnowledgeDistributed(KnowledgeDistributionInfo info);

    /// <summary>窓口が枠組みツール／ナレッジツールを呼び出した（Issue #28）。</summary>
    void OnFrontDeskToolCalled(FrontDeskToolCallInfo info);
}

/// <summary>
/// 何もしない観測先。Dummy を計測・通知なしで回す場合やテスト用。
/// 計測ログファイルへの追記も行わない。
/// </summary>
public sealed class NullAgentCallObserver : IAgentCallObserver
{
    public static readonly NullAgentCallObserver Instance = new();

    private NullAgentCallObserver()
    {
    }

    public void OnDiagnosticLog(string message) { }
    public void OnStepRecorded(AttemptStep step) { }
    public void OnApiCallCompleted(TokenUsage usage) { }
    public void OnApiCallMeasured(IReadOnlyList<ApiCallTiming> timings) { }
    public void OnCompactionDetected(CompactionDetectedInfo info) { }
    public void OnKnowledgeDistributed(KnowledgeDistributionInfo info) { }
    public void OnFrontDeskToolCalled(FrontDeskToolCallInfo info) { }
}

/// <summary>
/// 既定の観測先。通知をイベントとして流し（エンジンと画面が購読する）、
/// 計測記録は計測ログファイル（logs/timing-*.jsonl）へも追記する。
/// 組み立て側が生成してランナーへ注入し、購読も組み立て側で行う。
/// 購読側の例外で実行を止めないよう、各イベントは安全に発火する。
/// </summary>
public sealed class RunnerEventHub : IAgentCallObserver, IRunnerEvents
{
    private readonly string? _timingLogDirectory;

    public RunnerEventHub(string? timingLogDirectory)
    {
        _timingLogDirectory = timingLogDirectory;
    }

    /// <summary>継続セッションの診断通知（復元失敗、エラー時の無効化等）。</summary>
    public event Action<string>? DiagnosticLog;

    public event Action<AttemptStep>? StepRecorded;

    public event Action<TokenUsage>? ApiCallCompleted;

    public event Action<ApiCallTiming>? ApiCallMeasured;

    public event Action<CompactionDetectedInfo>? CompactionDetected;

    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;

    /// <summary>窓口ツール呼び出しの通知（窓口チャットのライブ更新用）。</summary>
    public event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled;

    public void OnDiagnosticLog(string message) => SafeInvoke(DiagnosticLog, message);

    public void OnStepRecorded(AttemptStep step) => SafeInvoke(StepRecorded, step);

    public void OnApiCallCompleted(TokenUsage usage) => SafeInvoke(ApiCallCompleted, usage);

    public void OnApiCallMeasured(IReadOnlyList<ApiCallTiming> timings)
    {
        if (timings.Count == 0)
        {
            return;
        }
        // 計測ログへの追記が先、イベント通知が後（従来の EmitTimings と同じ順序）
        TimingLog.AppendAll(_timingLogDirectory, timings);
        foreach (var timing in timings)
        {
            SafeInvoke(ApiCallMeasured, timing);
        }
    }

    public void OnCompactionDetected(CompactionDetectedInfo info) =>
        SafeInvoke(CompactionDetected, info);

    public void OnKnowledgeDistributed(KnowledgeDistributionInfo info) =>
        SafeInvoke(KnowledgeDistributed, info);

    public void OnFrontDeskToolCalled(FrontDeskToolCallInfo info) =>
        SafeInvoke(FrontDeskToolCalled, info);

    private static void SafeInvoke<T>(Action<T>? handler, T value)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }
}

/// <summary>
/// 観測先の例外を飲み込む安全化ラッパー。注入された観測先が何であれ、
/// 通知の失敗で本体の実行を止めないことを呼び出し側で保証する。
/// </summary>
internal sealed class SafeAgentCallObserver : IAgentCallObserver
{
    private readonly IAgentCallObserver _inner;

    internal SafeAgentCallObserver(IAgentCallObserver inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public void OnDiagnosticLog(string message) => Safe(() => _inner.OnDiagnosticLog(message));
    public void OnStepRecorded(AttemptStep step) => Safe(() => _inner.OnStepRecorded(step));
    public void OnApiCallCompleted(TokenUsage usage) => Safe(() => _inner.OnApiCallCompleted(usage));
    public void OnApiCallMeasured(IReadOnlyList<ApiCallTiming> timings) =>
        Safe(() => _inner.OnApiCallMeasured(timings));
    public void OnCompactionDetected(CompactionDetectedInfo info) =>
        Safe(() => _inner.OnCompactionDetected(info));
    public void OnKnowledgeDistributed(KnowledgeDistributionInfo info) =>
        Safe(() => _inner.OnKnowledgeDistributed(info));
    public void OnFrontDeskToolCalled(FrontDeskToolCallInfo info) =>
        Safe(() => _inner.OnFrontDeskToolCalled(info));

    private static void Safe(Action notify)
    {
        try
        {
            notify();
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }
}
