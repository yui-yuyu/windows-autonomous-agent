namespace Agent.Core.Models;

/// <summary>上司の介入の種類（窓口エージェントのツール呼び出しに対応）。</summary>
public enum SupervisorInterventionKind
{
    /// <summary>上司指示の差し込み（inject_directive）。</summary>
    Directive,
    /// <summary>実行中の活動の中止（cancel_current_activity）。</summary>
    Cancel,
    /// <summary>フレームワークの一時停止（pause_framework）。</summary>
    Pause,
    /// <summary>フレームワークの再開（resume_framework）。</summary>
    Resume,
    /// <summary>確認待ちへの応答（respond_attention）。</summary>
    AttentionResponse,
    /// <summary>新しい長期ゴール（枠組み）の登録（add_goal）。</summary>
    GoalAdded,
    /// <summary>アクティブな枠組みの切り替え（switch_goal）。</summary>
    GoalSwitched,
    /// <summary>枠組みのアーカイブ（archive_goal）。</summary>
    GoalArchived,
    /// <summary>既存枠組みの目的の更新（update_goal_purpose）。</summary>
    GoalPurposeUpdated,
    /// <summary>定時実行スケジュールの登録（add_schedule）。</summary>
    ScheduleAdded,
    /// <summary>定時実行スケジュールの取消（cancel_schedule）。</summary>
    ScheduleCancelled,
    /// <summary>既存枠組みの再開・版上げ（reopen_goal。Issue #35）。</summary>
    GoalReopened,
    /// <summary>親枠組みからの派生登録（derive_goal。Issue #35）。</summary>
    GoalDerived,
}

/// <summary>
/// 上司の介入履歴（§13 の原則：窓口のツール呼び出しはすべて状態に介入履歴として残す）。
/// 報告・ゴールツリーで「上司の介入」として見えるようにするための記録で、
/// 窓口セッションを初期化しても失われない。
/// </summary>
public sealed class SupervisorIntervention
{
    public SupervisorInterventionKind Kind { get; set; }
    /// <summary>介入の内容（指示文、応答の種類とメモ、中止理由、適用結果など）。</summary>
    public string Detail { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.Now;
}
