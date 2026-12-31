using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("resume_framework",
    "一時停止を解除して再開する。エラー停止からの復帰もこれで行う。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class ResumeFrameworkTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("一時停止中のフレームワークを再開する。")]
    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "resume_framework");
        return actions.ResumeFrameworkAsync(cancellationToken);
    }
}
