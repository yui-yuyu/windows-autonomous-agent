using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

/// <summary>
/// サイクル実行中のフェーズ遷移の通知（画面のライブ更新用）。
/// AttemptNumber は実行／検証フェーズでの試行番号。それ以外では null。
/// </summary>
public sealed record PhaseChangedInfo(
    int CycleNumber,
    CyclePhase Phase,
    int? AttemptNumber,
    string? GoalTitle);

/// <summary>
/// Execute 中にツール呼び出しが1件記録された通知（画面のライブ更新用）。
/// サイクル完了を待たず、ステップが記録されるたびに発火する。
/// </summary>
public sealed record StepRecordedInfo(
    int CycleNumber,
    int AttemptNumber,
    string? GoalTitle,
    AttemptStep Step);

/// <summary>
/// フェーズ／作業が1件終わった通知（画面のライブ更新用）。
/// サイクル完了を待たず、フェーズが終わるたびに発火し、ゴールツリーの
/// 実行中サイクルへフェーズノードが増分で現れる。
/// </summary>
public sealed record PhaseRecordedInfo(
    int CycleNumber,
    PhaseRecord Record);

/// <summary>
/// 窓口エージェントが枠組みツール（add_goal 等）やナレッジツールを
/// 呼び出した通知（窓口チャットのライブ更新用。Issue #28）。
/// 応答が全部返るまで画面が無反応に見えないよう、呼び出しの開始時点で発火する。
/// ToolName は関数ツールの名前（add_goal / knowledge_append 等）。
/// </summary>
public sealed record FrontDeskToolCallInfo(
    string ToolName);

/// <summary>
/// トークン使用量の途中経過の通知（画面のライブ更新用）。
/// TotalsToDate は「状態に保存された累計＋今サイクルでここまでに消費した分」の
/// 見込み累計で、API 呼び出しが終わるたびに増えていく。サイクル完了時には
/// 状態へ反映された確定値と一致する。
/// </summary>
public sealed record TokenUsageProgressInfo(
    int CycleNumber,
    TokenUsage TotalsToDate);
