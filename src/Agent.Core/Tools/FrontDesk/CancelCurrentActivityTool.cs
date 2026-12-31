using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("cancel_current_activity",
    "実行中のサイクル／短期ゴールを中止する。中止理由を引数に渡すこと。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class CancelCurrentActivityTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("実行中のサイクル／短期ゴールを中止する（協調的キャンセル）。中止された短期ゴールは理由つきで記録され、そのサイクルの報告に介入として残る。実行中でなければ何もしない。")]
    public Task<string> CancelCurrentActivityAsync(
        [Description("中止の理由（上司役の発話から読み取れる理由）")] string reason,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "cancel_current_activity");
        return actions.CancelCurrentActivityAsync(reason, cancellationToken);
    }
}
