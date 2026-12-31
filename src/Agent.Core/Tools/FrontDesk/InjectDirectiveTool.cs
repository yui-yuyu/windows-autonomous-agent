using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("inject_directive",
    "上司役の作業の進め方に関する指示を要約して差し込む。アクティブな枠組みへ記録され、プランナーが後の提案で参照する。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class InjectDirectiveTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("上司役の指示（作業の進め方に関する自由文の指示）を枠組みへ差し込む。指示は状態ストアに記録され、プランナーが今後の提案で参照する。")]
    public Task<string> InjectDirectiveAsync(
        [Description("指示の内容（上司役の発話を短く要約したもの）")] string directive,
        CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "inject_directive");
        return actions.InjectDirectiveAsync(directive, cancellationToken);
    }
}
