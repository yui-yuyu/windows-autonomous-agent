using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("switch_goal",
    "アクティブな枠組みを切り替える。実行中の作業がある場合は現在の活動を中止してから切り替わる。中止してよいか曖昧な場合は先に上司役へ確認すること。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class SwitchGoalTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("アクティブな枠組みを切り替える。今の枠組みは進捗ごと保存されて寝て、指定した枠組みが起きる。実行中の作業がある場合は、現在の活動を中止（介入として記録）してから切り替わる。")]
    public Task<string> SwitchGoalAsync(
        [Description("切り替え先の枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "switch_goal");
        return actions.SwitchGoalAsync(frameworkIdOrTitle, cancellationToken);
    }
}
