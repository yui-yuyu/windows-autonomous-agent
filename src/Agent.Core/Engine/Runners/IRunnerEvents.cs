using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// 継続セッション（プランナー／ワーカー／窓口）の呼び出し中に文脈圧縮
/// （要約圧縮）が発動したことの通知。SummaryInputTokens は要約生成呼び出しの
/// 入力トークン数（≒圧縮前の履歴量）、PostCompactionInputTokens は圧縮後最初の
/// 本体呼び出しの入力トークン数（≒圧縮後の履歴量）。取得できない場合は null。
/// </summary>
public sealed record CompactionDetectedInfo(
    CompactionRole Role,
    long? SummaryInputTokens,
    long? PostCompactionInputTokens);

/// <summary>
/// ランナー全体の途中経過イベントの購読側（Issue #53）。役割をまたぐ通知
/// （ステップ記録・トークン・計測・圧縮・ナレッジ配布）を1箇所で購読できる
/// ようにする。通知の発信側は IAgentCallObserver で、既定実装
/// RunnerEventHub がこのイベント群として流す。発火は任意であり、購読側の
/// 例外で実行を止めないよう、実装側は安全に発火すること。
/// </summary>
public interface IRunnerEvents
{
    /// <summary>
    /// Execute 中にツール呼び出しが1件記録されるたびに発火する（画面のライブ更新用）。
    /// トレースを持たない実装では発火しなくてよい。発火は任意であり、購読側の例外で
    /// 実行を止めないよう、実装側は安全に発火すること。
    /// </summary>
    event Action<AttemptStep>? StepRecorded;

    /// <summary>
    /// API 呼び出しが1回終わるたびに、その呼び出しのトークン使用量で発火する
    /// （画面のライブ更新用）。API を呼ばない実装では発火しなくてよい。
    /// </summary>
    event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>
    /// API 呼び出し1回分の計測が確定するたびに発火する（実行時間の計測用。
    /// Issue #42）。役割・フェーズ、LLM待ち時間、トークン、リクエスト本文の
    /// 大きさと文脈内訳を持つ。エンジンがフェーズ記録へ添付する。
    /// 計測を持たない実装では発火しなくてよい。
    /// </summary>
    event Action<ApiCallTiming>? ApiCallMeasured
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 継続セッションの呼び出し中に文脈圧縮（要約圧縮）が発動したときに発火する
    /// （圧縮の可視化用）。検出の仕組みを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<CompactionDetectedInfo>? CompactionDetected
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 役割へ共有ナレッジが配布されたときに発火する（可視化用。Issue #25）。
    /// エンジンがフェーズ記録へ「渡したナレッジ分類」として残し、画面にも流す。
    /// ナレッジを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<KnowledgeDistributionInfo>? KnowledgeDistributed
    {
        add { }
        remove { }
    }
}
