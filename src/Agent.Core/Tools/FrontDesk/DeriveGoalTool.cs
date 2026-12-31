using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("derive_goal",
    "親枠組みから派生した新しい枠組みを登録する（目的は別・素材は共通）。親の直近報告要約が文脈へ入り、親の作業フォルダを読み取り専用で参照できる。目的を省略すると親の目的を引き継ぐ。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class DeriveGoalTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("親枠組みから派生した新しい枠組みを登録する。目的は別だが素材（対象ファイル・調査結果）が共通する依頼で使う。親の直近報告要約と成果物の所在が文脈へ入り、親の作業フォルダを読み取り専用で参照できるため、同じ抽出・調査を繰り返さずに済む。目的を省略すると親の目的を引き継ぐ。")]
    public Task<string> DeriveGoalAsync(
        [Description("派生元の枠組みの Id または長期ゴールのタイトル")] string parentFrameworkIdOrTitle,
        [Description("新しい長期ゴールのタイトル")] string title,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（親と違う場合のみ）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか（親と違う場合のみ）")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "derive_goal");
        return actions.DeriveGoalAsync(parentFrameworkIdOrTitle, title, description,
            GoalPurposeFactory.Create(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }
}
