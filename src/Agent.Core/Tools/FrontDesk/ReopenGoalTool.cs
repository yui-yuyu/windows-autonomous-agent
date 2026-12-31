using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("reopen_goal",
    "既存の枠組みを再開・版上げする（同じ対象の続き・追加調査）。長期ゴールが v+1 になり、目的・文脈・成果物・作業フォルダを引き継いでロードマップだけ作り直す。達成済み・アーカイブ済みでも再開できる。タイトルや説明は追加依頼に合わせて更新してよい。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class ReopenGoalTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("既存の枠組みを再開・版上げする。同じ対象の続き・追加調査の依頼では、新しい枠組みを作らずこちらを使う。長期ゴールが v+1 になり、目的・これまでの文脈・成果物・作業フォルダを引き継いでロードマップだけ作り直す。達成済み・アーカイブ済みの枠組みでも再開できる。")]
    public Task<string> ReopenGoalAsync(
        [Description("再開する枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        [Description("新しい長期ゴールのタイトル（追加調査の内容に合わせて変える場合のみ）")] string? newTitle = null,
        [Description("新しい長期ゴールの説明（任意）")] string? newDescription = null,
        [Description("再開・版上げの理由（追加依頼の内容を短く）")] string? reason = null,
        [Description("目的の更新: 何のために使うか（変わる場合のみ）")] string? why = null,
        [Description("目的の更新: 背景・経緯（任意）")] string? background = null,
        [Description("目的の更新: 成果物を誰が読む／使うか（変わる場合のみ）")] string? audience = null,
        [Description("目的の更新: 何が分かったら／できたら成功か（変わる場合のみ）")] string? successDefinition = null,
        [Description("目的の更新: やらなくていいこと（変わる場合のみ）")] string? nonGoals = null,
        [Description("目的の更新: 成果物ファイルが要るか（変わる場合のみ。既定は不要）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "reopen_goal");
        return actions.ReopenGoalAsync(frameworkIdOrTitle, newTitle, newDescription,
            reason, GoalPurposeFactory.Create(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }
}
