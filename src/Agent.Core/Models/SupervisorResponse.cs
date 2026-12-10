namespace Agent.Core.Models;

/// <summary>確認型事項に対する上司役の応答の種類。</summary>
public enum SupervisorResponseKind
{
    /// <summary>承認: そのまま次のサイクルへ続行。</summary>
    Approve,
    /// <summary>方向修正: メモ（教訓）を残して続行。</summary>
    Redirect,
    /// <summary>やり直し: 同じ短期ゴールをもう一度実行。</summary>
    Retry,
    /// <summary>ゴール更新: 変更提案の内容で長期ゴールを新版にする。</summary>
    UpdateGoal,
}

/// <summary>上司役の応答の履歴記録。報告に紐付けて残す。</summary>
public sealed class SupervisorResponseRecord
{
    public SupervisorResponseKind Kind { get; set; }
    /// <summary>応答に添えられたメモ（方向修正の内容など）。</summary>
    public string Note { get; set; } = string.Empty;
    public DateTimeOffset RespondedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>応答者（上司役）。</summary>
    public string RespondedBy { get; set; } = "上司役";
}
