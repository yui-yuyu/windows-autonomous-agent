using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// 窓口エージェント（Phase C）の応答。表示する返答文と、解釈結果を分けて持つ。
/// 状態への作用（確認応答・上司指示・中止など）は、窓口セッションの関数ツール
/// （IFrontDeskActions ブリッジ）経由で行われるため、通常このレコードで運ぶのは
/// 返答文とトークン使用量だけになる。ResponseAction／SupervisorInstruction は、
/// ツールブリッジを持たない実装（Dummy のフォールバック）のための予備フィールド。
/// </summary>
public sealed record FrontDeskReply(
    string Text,
    TokenUsage Usage,
    SupervisorResponseKind? ResponseAction = null,
    string? ResponseNote = null,
    string? SupervisorInstruction = null);

/// <summary>
/// 報告配達文の生成依頼（Issue #38）。達成・確認待ち・エラー停止のタイミングで、
/// 会話層が窓口へ「会話の続きとして自然な報告文」を書かせるための材料。
/// MaterialText は申し送り（プランナー報告。無ければ作業概要）などの報告材料、
/// RecentHistoryLines は出所の会話履歴の直近分（依頼を受けたときの文脈）。
/// FallbackText は生成に失敗した場合に使う決定的な組み立て文。
/// </summary>
public sealed record FrontReportRequest(
    ReportDeliveryKind Kind,
    ConversationContext Conversation,
    string? FrameworkTitle,
    string MaterialText,
    IReadOnlyList<string> RecentHistoryLines,
    string FallbackText);

/// <summary>窓口の境界（Issue #53）。会話1ターンと報告配達文の生成を担う。</summary>
public interface IFrontDeskRunner
{
    /// <summary>
    /// 窓口エージェントが枠組みツール（add_goal 等）やナレッジツールを
    /// 呼び出したときに発火する（窓口チャットのライブ更新用。Issue #28）。
    /// 応答完了を待たず、呼び出しの開始時点で発火すること。購読側の例外で
    /// ツール呼び出しを止めないよう、実装側は安全に発火すること。
    /// 窓口ツールを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 窓口エージェント（Phase C）と1ターン会話する。呼び出し側（FrontDeskService）が
    /// 状態スナップショットの材料として AgentState と現在のフェーズを渡し、窓口は
    /// それを根拠に現況へ答える。状態への作用は窓口セッションの関数ツール
    /// （IFrontDeskActions ブリッジ）経由でのみ行い、エンジン／状態ストアを通る。
    /// </summary>
    Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken);

    /// <summary>
    /// 報告配達文を窓口に書かせる（Issue #38）。達成・確認待ち・エラー停止の
    /// ときだけ呼ばれる。材料（申し送り等）と依頼時の会話文脈から、会話の
    /// 続きとして自然な報告文を作る。確認待ちでは応答の選択肢も自然に伝える。
    /// 生成できない実装・失敗した場合は null を返し、呼び出し側が決定的な
    /// 組み立て文（FallbackText）へフォールバックする。
    /// </summary>
    Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken)
        => Task.FromResult<FrontDeskReply?>(null);
}
