using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Runners.Dummy.Shared;

namespace Agent.Runners.Dummy.FrontDesk;

internal static class DummyFrontDeskTurnPipelineFactory
{
    internal static DummyFrontDeskRunner Create(
        KnowledgeStore? knowledge, IAgentCallObserver observer,
        KnowledgeDistributor distributor, DummyCallMeasurement measurement,
        ConversationSessions sessions, IFrontDeskActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var handler = new DummyFrontChatHandler(knowledge, observer, actions);
        var chat = TurnPipeline.Compose<DummyFrontChatContext, FrontDeskReply>(
            handler.ChatAsync,
            [
                new ChatSessionMiddleware(sessions),
                new ChatMeasurementMiddleware(distributor, measurement),
            ]);
        // Dummy の報告配達は会話セッションを使わず、通常会話と直列化しない。
        var report = TurnPipeline.Compose<FrontReportRequest, FrontDeskReply?>(
            DummyFrontReportHandler.ReportAsync,
            [new ReportMeasurementMiddleware(measurement)]);
        return new DummyFrontDeskRunner(chat, report);
    }
}

internal sealed record DummyFrontChatContext(
    AgentState State, string UserMessage, CyclePhase CurrentPhase, EngineRunState RunState,
    string? LoopError, ConversationContext Conversation)
{
    internal KnowledgeDistributionState Distribution { get; set; } = null!;
    internal string Text { get; set; } = null!;
}

internal sealed class ChatSessionMiddleware(ConversationSessions sessions)
    : ITurnMiddleware<DummyFrontChatContext, FrontDeskReply>
{
    public Task<FrontDeskReply> InvokeAsync(
        DummyFrontChatContext context, TurnDelegate<DummyFrontChatContext, FrontDeskReply> next,
        CancellationToken cancellationToken) =>
        sessions.RunTurnAsync(context.Conversation.ConversationKey, async distribution =>
        {
            context.Distribution = distribution;
            context.Text = context.UserMessage.Trim();
            var result = await next(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);
}

internal sealed class ChatMeasurementMiddleware(
    KnowledgeDistributor distributor, DummyCallMeasurement measurement)
    : ITurnMiddleware<DummyFrontChatContext, FrontDeskReply>
{
    public Task<FrontDeskReply> InvokeAsync(
        DummyFrontChatContext context, TurnDelegate<DummyFrontChatContext, FrontDeskReply> next,
        CancellationToken cancellationToken)
    {
        // 窓口は目次だけを配り、発話はトリム前の文字数で計測する。
        measurement.Measure(AgentCallKind.FrontDeskChat, context.State.ActiveFramework,
            distributor.KnowledgeSectionFor(KnowledgeRole.Front, context.Distribution).Length,
            context.UserMessage.Length);
        return next(context, cancellationToken);
    }
}

internal sealed class ReportMeasurementMiddleware(DummyCallMeasurement measurement)
    : ITurnMiddleware<FrontReportRequest, FrontDeskReply?>
{
    public Task<FrontDeskReply?> InvokeAsync(
        FrontReportRequest request, TurnDelegate<FrontReportRequest, FrontDeskReply?> next,
        CancellationToken cancellationToken)
    {
        measurement.Measure(AgentCallKind.FrontDeskReport, otherChars: request.MaterialText.Length);
        return next(request, cancellationToken);
    }
}
