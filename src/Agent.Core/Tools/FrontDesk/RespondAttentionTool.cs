using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("respond_attention",
    "確認待ちへの応答を適用する。action は approve（承認）／redirect（方向修正、note に修正内容）／retry（やり直し）／update_goal（ゴール更新、変更提案がある場合のみ）。上司役の発話が明確に解釈できるときだけ呼ぶこと。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class RespondAttentionTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("確認待ちの報告へ上司役の応答を適用する。action は approve（承認）／redirect（方向修正）／retry（やり直し）／update_goal（ゴール更新）。方向修正の場合は note に修正内容を入れる。確認待ちが無い、または変更提案が無いのに update_goal を指定した場合は適用されない。")]
    public Task<string> RespondAttentionAsync(
        [Description("応答の種類: approve / redirect / retry / update_goal")] string action,
        [Description("方向修正の内容などの補足メモ（任意）")] string? note,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "respond_attention");
        return actions.RespondAttentionAsync(action, note, cancellationToken);
    }
}
