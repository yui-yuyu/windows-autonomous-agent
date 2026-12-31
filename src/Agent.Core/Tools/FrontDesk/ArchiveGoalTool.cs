using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("archive_goal",
    "達成／中止した枠組みをアーカイブする。記録は残るが一覧の通常表示と切り替え先からは外れる。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class ArchiveGoalTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("達成／中止した枠組みをアーカイブして整理する。記録は残るが、一覧の通常表示と切り替え先からは外れる。アクティブな枠組みをアーカイブすると、実行中なら中止してから閉じ、アクティブ無しになる。")]
    public Task<string> ArchiveGoalAsync(
        [Description("アーカイブする枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "archive_goal");
        return actions.ArchiveGoalAsync(frameworkIdOrTitle, cancellationToken);
    }
}
