using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("get_status",
    "現在の状態スナップショット（稼働状態・登録簿・アクティブ枠組みの目的・直近報告・確認待ち・スケジュール・累計トークン）を取得する（読み取り専用）。状態の詳細が要る場面では推測せずこれで確認すること。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class GetStatusTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("現在の状態（枠組みの登録簿、アクティブな枠組みの長期ゴールと目的、ロードマップ進捗、直近の報告、確認待ち、累計トークン、現在のフェーズ）を取得する。状況を正確に把握し直したいときに使う。")]
    public Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "get_status");
        return actions.GetStatusAsync(cancellationToken);
    }
}
