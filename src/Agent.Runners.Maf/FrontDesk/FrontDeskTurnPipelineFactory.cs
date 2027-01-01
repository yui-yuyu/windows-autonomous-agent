using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Transport;
using Microsoft.Agents.AI;

namespace Agent.Runners.Maf.FrontDesk;

internal static class FrontDeskTurnPipelineFactory
{
    internal static FrontDeskRunner Create(
        AgentSettings settings, IAgentCallObserver observer, AgentCallExecutor executor,
        KnowledgeDistributor distributor, FrontDeskSessions sessions)
    {
        var handler = new FrontDeskTurnHandler(executor, sessions);
        var chat = TurnPipeline.Compose<FrontChatContext, FrontDeskReply>(
            handler.ChatAsync,
            [
                new TimingMiddleware<FrontChatContext, FrontDeskReply>(AgentCallKind.FrontDeskChat),
                new ChatResponseMiddleware(settings, observer),
                new ChatSessionMiddleware(sessions),
                new FrontKnowledgeMiddleware(distributor),
            ]);
        var report = TurnPipeline.Compose<FrontReportContext, FrontDeskReply?>(
            handler.ReportAsync,
            [
                new TimingMiddleware<FrontReportContext, FrontDeskReply?>(AgentCallKind.FrontDeskReport),
                new ReportDeliveryMiddleware(sessions, observer),
            ]);
        return new FrontDeskRunner(chat, report);
    }
}

internal sealed class FrontReportContext(FrontReportRequest request)
{
    internal FrontReportRequest Request => request;
    internal string Prompt { get; set; } = null!;
}

internal sealed record FrontChatContext(
    AgentState State, string UserMessage, EngineRunState RunState, string? LoopError,
    ConversationContext Conversation)
{
    internal AIAgent Agent { get; set; } = null!;
    internal AgentSession Session { get; set; } = null!;
    internal KnowledgeDistributionState Distribution { get; set; } = null!;
    internal string Prompt { get; set; } = null!;
}

internal sealed class ChatSessionMiddleware(FrontDeskSessions sessions)
    : ITurnMiddleware<FrontChatContext, FrontDeskReply>
{
    public Task<FrontDeskReply> InvokeAsync(
        FrontChatContext context, TurnDelegate<FrontChatContext, FrontDeskReply> next,
        CancellationToken cancellationToken)
    {
        var key = context.Conversation.ConversationKey;
        return sessions.Conversations.RunTurnAsync(key, async distribution =>
        {
            context.Agent = sessions.CreateAgent(context.Conversation.Channel, includeTools: true);
            context.Session = await sessions.LoadAsync(context.Agent, key, distribution, cancellationToken);
            context.Distribution = distribution;
            var reply = await next(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await sessions.SaveAsync(key, context.Agent, context.Session, distribution, cancellationToken);
            return reply;
        }, cancellationToken);
    }
}

internal sealed class FrontKnowledgeMiddleware(KnowledgeDistributor distributor)
    : ITurnMiddleware<FrontChatContext, FrontDeskReply>
{
    public Task<FrontDeskReply> InvokeAsync(
        FrontChatContext context, TurnDelegate<FrontChatContext, FrontDeskReply> next,
        CancellationToken cancellationToken)
    {
        // 目次だけを配布し、本文は knowledge_read で引く。
        context.Prompt = FrontDeskPrompts.BuildChat(
            context.State, context.UserMessage, context.RunState, context.LoopError,
            distributor.KnowledgeSectionFor(KnowledgeRole.Front, context.Distribution));
        return next(context, cancellationToken);
    }
}

internal sealed class FrontDeskTurnHandler(AgentCallExecutor executor, FrontDeskSessions sessions)
{
    internal async Task<FrontDeskReply> ChatAsync(FrontChatContext context, CancellationToken cancellationToken)
    {
        var run = await executor.RunObservedAsync(
            context.Agent, context.Session, context.Prompt, AgentCallKind.FrontDeskChat,
            FrontDeskPrompts.FrontCompactionMarker, CompactionRole.FrontDesk,
            includeScopeTotal: true, cancellationToken,
            onCompactionDetected: _ => context.Distribution.Forget());
        return new FrontDeskReply(AgentResponseText.ExtractFinalText(run.Response), run.Usage);
    }

    internal async Task<FrontDeskReply?> ReportAsync(FrontReportContext context, CancellationToken cancellationToken)
    {
        var agent = sessions.CreateAgent(context.Request.Conversation.Channel, includeTools: false);
        var session = await agent.CreateSessionAsync(cancellationToken);
        var run = await executor.RunObservedAsync(
            agent, session, context.Prompt, AgentCallKind.FrontDeskReport,
            FrontDeskPrompts.FrontCompactionMarker, null, includeScopeTotal: true, cancellationToken);
        return new FrontDeskReply(AgentResponseText.ExtractFinalText(run.Response), run.Usage);
    }
}
