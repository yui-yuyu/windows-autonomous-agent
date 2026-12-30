using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ダミー実装の共有基盤（Issue #53）。共有ナレッジ配布の再現、合成計測記録、
/// イベント発火を担い、役割別ダミーランナーが共通で使う。
/// </summary>
internal sealed class DummyAgentRuntime
{
    internal KnowledgeStore? Knowledge { get; }
    private readonly string? _timingLogDirectory;
    private readonly Dictionary<KnowledgeRole, string> _knowledgeHashes = new();

    internal DummyAgentRuntime(KnowledgeStore? knowledgeStore, string? timingLogDirectory)
    {
        Knowledge = knowledgeStore;
        _timingLogDirectory = timingLogDirectory;
    }

    /// <summary>ダミーは文脈圧縮を持たないため発火しない。</summary>
    public event Action<CompactionDetectedInfo>? CompactionDetected
    {
        add { }
        remove { }
    }

    /// <summary>ナレッジ配布の通知を安全に発火する。</summary>
    internal void RaiseKnowledgeDistributed(KnowledgeDistributionInfo info)
    {
        try
        {
            KnowledgeDistributed?.Invoke(info);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>API 呼び出し完了の通知を安全に発火する。</summary>
    internal void RaiseApiCallCompleted(TokenUsage usage)
    {
        try
        {
            ApiCallCompleted?.Invoke(usage);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>API 呼び出し計測の通知（Issue #42。ダミーは決定的な合成記録を出す）。</summary>
    public event Action<ApiCallTiming>? ApiCallMeasured;

    /// <summary>
    /// 計測経路の配線確認用に、API 呼び出し1回分の合成計測記録を出す
    /// （Issue #42）。ダミーはプロンプトを持たないため、文脈内訳は目的と
    /// 共有ナレッジの文字数から組み立て、リクエスト本文の大きさは内訳の
    /// 合計に一致させる。計測ログの追記も本物と同じ経路を通る。
    /// </summary>
    internal void Measure(
        string role, string operation, GoalFramework? framework = null,
        long knowledgeChars = 0, long otherChars = 0)
    {
        try
        {
            var breakdown = new List<ContextPartSize>();
            void Add(string label, long chars)
            {
                if (chars > 0)
                {
                    breakdown.Add(new ContextPartSize { Label = label, Chars = chars });
                }
            }
            if (framework is not null)
            {
                Add("目的", string.Join("\n", framework.Purpose.ToPromptLines()).Length);
                Add("今回のプロンプト（その他）",
                    framework.Goal.Title.Length + framework.Goal.Description.Length);
            }
            Add("共有ナレッジ", knowledgeChars);
            Add("今回のプロンプト（その他）", otherChars);
            if (breakdown.Count == 0)
            {
                Add("今回のプロンプト（その他）", 1);
            }
            var timing = new ApiCallTiming
            {
                Role = role,
                Operation = operation,
                StartedAt = DateTimeOffset.Now,
                DurationMilliseconds = 0,
                RequestChars = breakdown.Sum(p => p.Chars),
                ContextBreakdown = breakdown,
            };
            TimingLog.AppendAll(_timingLogDirectory, new[] { timing });
            ApiCallMeasured?.Invoke(timing);
        }
        catch
        {
            // 計測の失敗で実行を止めない
        }
    }

    /// <summary>役割へ共有ナレッジが配布されたときに発火する（可視化用）。</summary>
    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;

    /// <summary>
    /// 共有ナレッジの配布を再現する。タグに合う分類（本文のあるもの）を
    /// KnowledgeStore から組み立て、配布イベントを発火する。本文自体は使わない
    /// （ダミーはプロンプトを持たないため、配線と可視化の再現が目的）。
    /// 前回と同じ内容なら Unchanged として通知する。
    /// </summary>
    internal long DistributeKnowledge(KnowledgeRole role, bool includeIndex = false)
    {
        if (Knowledge is null)
        {
            return 0;
        }
        try
        {
            var distribution = Knowledge.BuildDistribution(role, includeIndex);
            if (distribution.CategoryTitles.Count == 0 && !includeIndex)
            {
                return 0;
            }
            var unchanged = _knowledgeHashes.TryGetValue(role, out var previous)
                            && previous == distribution.ContentHash;
            _knowledgeHashes[role] = distribution.ContentHash;
            KnowledgeDistributed?.Invoke(new KnowledgeDistributionInfo(
                role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
            return distribution.Section.Length;
        }
        catch
        {
            // 通知・読み込みの失敗で実行を止めない
            return 0;
        }
    }

    /// <summary>Execute 中にダミーステップが記録されるたびに発火する（ライブ更新用）。</summary>
    public event Action<AttemptStep>? StepRecorded;

    /// <summary>ダミーは API を呼ばないため発火しない。</summary>
    public event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>ダミー窓口がツール相当の作用を行うときに発火する（窓口チャットのライブ更新用）。</summary>
    public event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled;

    /// <summary>窓口ツール呼び出しの通知（例外は飲み込む）。</summary>
    internal void RaiseFrontDeskToolCalled(string toolName)
    {
        try
        {
            FrontDeskToolCalled?.Invoke(new FrontDeskToolCallInfo(toolName));
        }
        catch
        {
            // 通知の失敗で作用を止めない
        }
    }

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    internal void RaiseStepRecorded(AttemptStep step)
    {
        try
        {
            StepRecorded?.Invoke(step);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }
}
