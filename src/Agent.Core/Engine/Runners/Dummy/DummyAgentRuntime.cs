using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ダミー実装の共有基盤（Issue #53）。共有ナレッジ配布の再現と合成計測記録を
/// 担い、役割別ダミーランナーが共通で使う。途中経過の通知先は本物と同じく
/// 組み立て側から注入される IAgentCallObserver（Issue #53 続き）。
/// </summary>
internal sealed class DummyAgentRuntime
{
    internal KnowledgeStore? Knowledge { get; }

    /// <summary>途中経過の通知先（例外は安全化ラッパーで飲み込む）。</summary>
    internal IAgentCallObserver Observer { get; }

    private readonly Dictionary<KnowledgeRole, string> _knowledgeHashes = new();

    internal DummyAgentRuntime(KnowledgeStore? knowledgeStore, IAgentCallObserver observer)
    {
        Knowledge = knowledgeStore;
        Observer = new SafeAgentCallObserver(
            observer ?? throw new ArgumentNullException(nameof(observer)));
    }

    /// <summary>
    /// 計測経路の配線確認用に、API 呼び出し1回分の合成計測記録を出す
    /// （Issue #42）。ダミーはプロンプトを持たないため、文脈内訳は目的と
    /// 共有ナレッジの文字数から組み立て、リクエスト本文の大きさは内訳の
    /// 合計に一致させる。計測ログの追記も本物と同じ経路を通る。
    /// </summary>
    internal void Measure(
        AgentCallKind callKind, GoalFramework? framework = null,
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
            var observation = callKind.Observation();
            var timing = new ApiCallTiming
            {
                Role = observation.TimingRole,
                Operation = observation.TimingOperation,
                StartedAt = DateTimeOffset.Now,
                DurationMilliseconds = 0,
                RequestChars = breakdown.Sum(p => p.Chars),
                ContextBreakdown = breakdown,
            };
            Observer.OnApiCallMeasured(new[] { timing });
        }
        catch
        {
            // 計測の失敗で実行を止めない
        }
    }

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
            Observer.OnKnowledgeDistributed(new KnowledgeDistributionInfo(
                role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
            return distribution.Section.Length;
        }
        catch
        {
            // 通知・読み込みの失敗で実行を止めない
            return 0;
        }
    }
}
