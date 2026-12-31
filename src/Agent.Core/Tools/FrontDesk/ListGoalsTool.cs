using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("list_goals",
    "登録簿の枠組み一覧（状態・進捗・確認待ちの有無）を見る（読み取り専用）。作業依頼の3分類（再開・派生・新規）の判断前に確認すること。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class ListGoalsTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("登録簿の枠組み（長期ゴール）一覧を取得する。各枠組みの状態（下書き／作業中／休止中／達成／アーカイブ）、進捗、確認待ちの有無が分かる。読み取り専用。")]
    public Task<string> ListGoalsAsync(CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "list_goals");
        return actions.ListGoalsAsync(cancellationToken);
    }
}
