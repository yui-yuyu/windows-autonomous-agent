using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Diagnostics;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Microsoft.Agents.AI;

namespace Agent.Runners.Maf.Shared;

/// <summary>
/// 観測付き実行の結果。応答と確定済み usage に加え、文脈圧縮の検出結果
/// （ワーカーがステップ列へマーカーを置くための材料）を持つ。
/// </summary>
internal sealed record ObservedAgentRun(
    AgentResponse Response,
    TokenUsage Usage,
    bool CompactionDetected,
    long? CompactionSummaryInputTokens,
    long? PostCompactionInputTokens);

/// <summary>
/// 観測付き実行ラッパー（Issue #53 続き）。セッションログの開始、
/// プロンプト文字数の申告、実行、計測記録の通知、usage の確定と通知、
/// 圧縮検出の通知という計測の段取りをここに集約し、役割別ランナーは
/// プロンプト組み立てと結果解釈だけを行う。継承ではなく合成で、
/// MafRunnerFactory が生成し、全ランナーが共有する。
/// 通知先は IAgentCallObserver として注入され、例外は安全化ラッパーで
/// 飲み込むため、計測・通知の失敗で実行は止まらない。
/// </summary>
internal sealed class AgentCallExecutor
{
    private readonly AgentSettings _settings;
    private readonly IAgentCallObserver _observer;

    internal AgentCallExecutor(AgentSettings settings, IAgentCallObserver observer)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _observer = new SafeAgentCallObserver(
            observer ?? throw new ArgumentNullException(nameof(observer)));
    }

    /// <summary>
    /// エージェントを1ターン実行し、計測の段取りを通して応答と usage を返す。
    /// compactionMarker は文脈圧縮の要約リクエスト検出用（単発セッションでは
    /// null で検出しない）。compactionRole が指定された場合だけ圧縮検出を
    /// 通知し、その直前に onCompactionDetected（ナレッジ配布指紋の破棄等、
    /// 呼び出し側の後処理）を呼ぶ。includeScopeTotal は継続セッション用で、
    /// 圧縮の要約呼び出し分も含めたスコープ合計で usage を確定する。
    /// 例外・キャンセルはそのまま伝播し、計測記録の通知だけ finally で行う
    /// （usage の通知は成功時のみ）。
    /// </summary>
    internal async Task<ObservedAgentRun> RunObservedAsync(
        AIAgent agent, AgentSession session, string prompt,
        AgentCallKind callKind,
        string? compactionMarker, CompactionRole? compactionRole,
        bool includeScopeTotal, CancellationToken cancellationToken,
        Action<CompactionDetectedInfo>? onCompactionDetected = null)
    {
        var observation = callKind.Observation();
        using var log = SessionLog.Begin(
            _settings.LogDirectory, observation.LogKind, observation.RoleName,
            _settings.ResolvedModelName);
        log.CompactionMarker = compactionMarker;
        TimingScope.DeclarePromptChars(prompt);
        AgentResponse response;
        try
        {
            response = await agent.RunAsync(
                prompt, session, cancellationToken: cancellationToken);
        }
        finally
        {
            var timings = log.Timings;
            if (timings.Count > 0)
            {
                _observer.OnApiCallMeasured(timings);
            }
        }
        var usage = ResolveUsage(response.Usage, log, includeScopeTotal);
        _observer.OnApiCallCompleted(usage);
        CompactionDetectedInfo? compaction = null;
        if (log.CompactionDetected && compactionRole is { } detectedRole)
        {
            compaction = new CompactionDetectedInfo(
                detectedRole,
                log.CompactionSummaryUsage?.InputTokens,
                log.PostCompactionInputTokens);
            onCompactionDetected?.Invoke(compaction);
            _observer.OnCompactionDetected(compaction);
        }
        return new ObservedAgentRun(
            response, usage, log.CompactionDetected,
            log.CompactionSummaryUsage?.InputTokens, log.PostCompactionInputTokens);
    }

    /// <summary>
    /// 応答の UsageDetails とセッションログ（ボディ由来）の usage を突き合わせて確定する。
    /// UsageDetails が取れなければボディ由来の合計を使い、取れていても
    /// キャッシュ内訳の欠けた項目はボディ由来の値で補う（キャッシュライト対策）。
    ///
    /// includeScopeTotal（継続セッション用）: 応答の UsageDetails は
    /// エージェント自身の呼び出し（ツール往復を含む）を合算して返るが、CompactionProvider が
    /// 裏側で別途に行う要約生成の呼び出しは含まれない（モック実測で確認済み）。一方、
    /// セッションログはトランスポート層でスコープ内の全応答を記録するため、その合計には
    /// 要約呼び出しも含まれる。そこで、usage を取得できた応答が複数ある場合は、
    /// ログ合計と項目ごとの max を取って確定する。加算にしないのは、キャッシュライトの
    /// ように FillCacheFrom 経由で既にログ由来の値が混ざっている項目があり、
    /// 足すと二重計上になるため。単発セッションは従来どおり（対象外）。
    /// </summary>
    private static TokenUsage ResolveUsage(
        Microsoft.Extensions.AI.UsageDetails? details, SessionLog log,
        bool includeScopeTotal = false)
    {
        var usage = FromUsageDetails(details);
        if (usage is null)
        {
            return log.TotalUsage.Normalized();
        }
        usage = usage.FillCacheFrom(log.TotalUsage);
        if (includeScopeTotal && log.UsageResponseCount >= 2)
        {
            usage = usage.MaxWith(log.TotalUsage);
        }
        return usage.Normalized();
    }

    /// <summary>
    /// MAF の UsageDetails を TokenUsage に変換する。全て未設定なら null。
    /// キャッシュリードは CachedInputTokenCount（Responses の cached_tokens 由来）。
    /// キャッシュライトは専用プロパティが無いため AdditionalCounts の候補キーを探し、
    /// 無ければ 0 のままにして呼び出し側でボディ由来の値にフォールバックさせる。
    /// </summary>
    private static TokenUsage? FromUsageDetails(Microsoft.Extensions.AI.UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }
        long cacheWrite = 0;
        if (usage.AdditionalCounts is not null)
        {
            foreach (var key in new[]
                     {
                         "CacheWriteTokenCount", "CacheWriteTokens", "cache_write_tokens",
                         "CacheWriteInputTokenCount",
                     })
            {
                if (usage.AdditionalCounts.TryGetValue(key, out var value) && value > 0)
                {
                    cacheWrite = value;
                    break;
                }
            }
        }
        var result = new TokenUsage(
            usage.InputTokenCount ?? 0,
            usage.OutputTokenCount ?? 0,
            usage.TotalTokenCount ?? 0,
            usage.CachedInputTokenCount ?? 0,
            cacheWrite).Normalized();
        return result.InputTokens == 0 && result.OutputTokens == 0 && result.TotalTokens == 0
            ? null
            : result;
    }
}
