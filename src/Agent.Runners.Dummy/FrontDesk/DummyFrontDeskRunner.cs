using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.FrontDesk;

/// <summary>窓口のダミー実装（決定的キーワード判定）。</summary>
internal sealed class DummyFrontDeskRunner(
    TurnDelegate<DummyFrontChatContext, FrontDeskReply> chat,
    TurnDelegate<FrontReportRequest, FrontDeskReply?> report) : IFrontDeskRunner
{
    public Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken) =>
        chat(new DummyFrontChatContext(state, userMessage, currentPhase, runState, loopError,
            conversation), cancellationToken);

    public Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken) =>
        report(request, cancellationToken);
}
