using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("get_framework_report",
    "枠組みの実施内容（直近報告: プランナーの申し送り全文・成果物の所在・次にやること・枠組みメモ直近分）を読む（読み取り専用）。作業結果や成果物について聞かれたら推測せずこれで確認すること。申し送りが依頼者向け報告の本文で、get_status 側は短縮表示のため、詳しく答える場合はこちらで全文を読む。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class GetFrameworkReportTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("枠組みの実施内容（直近のサイクル報告の要約: 完了内容・成果物の所在・長期ゴールへの進捗・次にやること）を取得する。作業結果や成果物について聞かれたら、推測せずこれで確認すること。対象を省略するとアクティブな枠組み。読み取り専用。")]
    public Task<string> GetFrameworkReportAsync(
        [Description("対象の枠組みの Id または長期ゴールのタイトル（任意。省略時はアクティブな枠組み）")] string? frameworkIdOrTitle = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "get_framework_report");
        return actions.GetFrameworkReportAsync(frameworkIdOrTitle, cancellationToken);
    }
}
