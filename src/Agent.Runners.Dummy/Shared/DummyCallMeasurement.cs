using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Shared;

/// <summary>ダミー呼び出しの合成計測記録を通知する。</summary>
internal sealed class DummyCallMeasurement(IAgentCallObserver observer)
{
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
            observer.OnApiCallMeasured(new[] { timing });
        }
        catch
        {
            // 計測の失敗で実行を止めない
        }
    }
}
