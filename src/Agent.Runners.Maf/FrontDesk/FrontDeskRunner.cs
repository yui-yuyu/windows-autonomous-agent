using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Maf.FrontDesk;

internal sealed class FrontDeskRunner(
    TurnDelegate<FrontChatContext, FrontDeskReply> chat,
    TurnDelegate<FrontReportContext, FrontDeskReply?> report) : IFrontDeskRunner
{
    public Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken) =>
        chat(new FrontChatContext(state, userMessage, runState, loopError, conversation), cancellationToken);

    public Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken) =>
        report(new FrontReportContext(request), cancellationToken);
}
