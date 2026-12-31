using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("update_goal_purpose",
    "既存の枠組みの目的を部分更新する（聞き取れた項目だけ。空で渡した項目は既存の記録が保持される）。対象を省略するとアクティブな枠組み。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class UpdateGoalPurposeTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("既存の枠組みの目的を後から更新する。目的が未記録／不足している枠組みへ、深掘りで聞き取れた項目だけを部分更新で記録する（空で渡した項目は既存の記録を保持する）。対象を省略するとアクティブな枠組みが対象になる。")]
    public Task<string> UpdateGoalPurposeAsync(
        [Description("対象の枠組みの Id または長期ゴールのタイトル（任意。省略時はアクティブな枠組み）")] string? frameworkIdOrTitle = null,
        [Description("目的: 何のために使うか（聞き取れた場合のみ）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか（聞き取れた場合のみ）")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か（聞き取れた場合のみ）")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール。聞き取れた場合のみ）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか（判断できた場合のみ。既定は不要）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "update_goal_purpose");
        return actions.UpdateGoalPurposeAsync(frameworkIdOrTitle,
            GoalPurposeFactory.Create(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }
}
