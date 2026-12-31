using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("pause_framework",
    "一時停止する。現在のサイクルが終わったところで止まり、再起動後も維持される。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class PauseFrameworkTool(
    IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("フレームワークを一時停止する。現在のサイクルが終わったところで止まり、再開まで新しいサイクルは始まらない。")]
    public Task<string> PauseFrameworkAsync(CancellationToken cancellationToken)
    {
        ToolNotification.Notify(onToolCalled, "pause_framework");
        return actions.PauseFrameworkAsync(cancellationToken);
    }
}
