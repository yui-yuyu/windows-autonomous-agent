using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("cancel_schedule",
    "定時実行を取り消す。以後の発火と実行待ち分が止まる（実行中の回はそのまま続く）。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class CancelScheduleTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("定時実行スケジュールを取り消す。以後の発火が止まり、実行待ち分も取り除かれる。実行中の回はそのまま続く。枠組みと記録は残る。")]
    public Task<string> CancelScheduleAsync(
        [Description("取り消すスケジュールの Id、枠組みの Id、または長期ゴールのタイトル")] string scheduleIdOrFrameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "cancel_schedule");
        return actions.CancelScheduleAsync(scheduleIdOrFrameworkIdOrTitle, cancellationToken);
    }
}
