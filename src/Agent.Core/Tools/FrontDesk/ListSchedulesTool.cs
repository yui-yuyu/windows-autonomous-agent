using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("list_schedules",
    "定時実行スケジュール一覧と実行キュー（次回発火時刻・実行待ち）を見る（読み取り専用）。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class ListSchedulesTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("定時実行スケジュール一覧と実行キューの状態を取得する（次回発火時刻・実行待ちの有無）。読み取り専用。")]
    public Task<string> ListSchedulesAsync(CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "list_schedules");
        return actions.ListSchedulesAsync(cancellationToken);
    }
}
