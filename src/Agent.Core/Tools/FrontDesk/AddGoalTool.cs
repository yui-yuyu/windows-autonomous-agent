using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("add_goal",
    "新しい長期ゴールを登録する。呼ぶ前に目的を深掘りし、聞き取った内容を引数に構造化して渡すこと。作業中の枠組みが無ければ登録した枠組みがそのまま動き出し、作業中があれば下書きとして積まれる（開始は switch_goal）。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class AddGoalTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("新しい長期ゴールの枠組みを登録する。呼ぶ前に受け答えで目的を深掘りすること（何のために使うか／誰が読むか／何が分かったら成功か／やらなくていいこと）。聞き取った目的は引数に構造化して渡し、枠組みに記録される。作業中の枠組みが無ければ登録した枠組みがそのまま動き出し、作業中があれば下書きとして積まれる（開始は switch_goal）。")]
    public Task<string> AddGoalAsync(
        [Description("長期ゴールのタイトル")] string title,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（深掘りで聞き取った内容）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "add_goal");
        return actions.AddGoalAsync(title, description,
            GoalPurposeFactory.Create(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }
}
