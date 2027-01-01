using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Transport;

namespace Agent.Runners.Maf.Planner;

internal static class PlannerTurnPipelineFactory
{
    internal static PlannerRunner Create(
        AgentSettings settings, ToolSetup? toolSetup, IAgentCallObserver observer,
        AgentCallExecutor executor, KnowledgeDistributor distributor,
        MafOneShotRunner oneShot, GoalFramework framework, PlannerSession session)
    {
        var sessionMiddleware = new PlannerSessionMiddleware(session);
        var handler = new PlannerTurnHandler(executor);
        var structured = TurnPipeline.Compose<PlannerTurnContext, PlannerResponse>(
            handler.HandleAsync, [sessionMiddleware, new PlannerKnowledgeMiddleware(distributor)]);
        var reporting = TurnPipeline.Compose<PlannerTurnContext, PlannerResponse>(
            handler.HandleAsync, [sessionMiddleware]);

        var fallback = new PlannerOneShotFallback(structured, settings, observer, distributor, oneShot);
        return new PlannerRunner(framework,
            new RoadmapCreation(settings, framework, fallback),
            new RoadmapEvaluation(settings, framework, fallback),
            new GoalProposals(settings, framework, toolSetup, fallback),
            new FeasibilityJudgment(settings, framework, toolSetup, fallback),
            new PlannerReports(reporting, observer));
    }
}

internal sealed record PlannerResponse(string Text, TokenUsage Usage);

internal sealed class PlannerTurnContext(AgentCallKind callKind, string prompt)
{
    internal AgentCallKind CallKind => callKind;
    internal string Prompt { get; set; } = prompt;
    internal PlannerSession.PreparedSession Prepared { get; set; } = null!;
    internal KnowledgeDistributionState Distribution { get; set; } = null!;
}

internal sealed class PlannerSessionMiddleware(PlannerSession session)
    : ITurnMiddleware<PlannerTurnContext, PlannerResponse>
{
    public Task<PlannerResponse> InvokeAsync(
        PlannerTurnContext context, TurnDelegate<PlannerTurnContext, PlannerResponse> next,
        CancellationToken cancellationToken) =>
        session.Gate.RunAsync(async () =>
        {
            var prepared = await session.LoadAsync(cancellationToken);
            context.Prepared = prepared;
            context.Distribution = session.Gate.Distribution;
            // テキストと使用量を確定してから保存する。JSON の解釈と再試行はゲートの外。
            var response = await next(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await session.SaveAsync(prepared, cancellationToken);
            return response;
        }, cancellationToken);
}

internal sealed class PlannerKnowledgeMiddleware(KnowledgeDistributor distributor)
    : ITurnMiddleware<PlannerTurnContext, PlannerResponse>
{
    public Task<PlannerResponse> InvokeAsync(
        PlannerTurnContext context, TurnDelegate<PlannerTurnContext, PlannerResponse> next,
        CancellationToken cancellationToken)
    {
        context.Prompt = KnowledgeDistributor.WithKnowledge(context.Prompt,
            distributor.KnowledgeSectionFor(
                KnowledgeRole.Planner, context.Distribution, context.Prepared.GoalVersion));
        return next(context, cancellationToken);
    }
}

internal sealed class PlannerTurnHandler(AgentCallExecutor executor)
{
    internal async Task<PlannerResponse> HandleAsync(
        PlannerTurnContext context, CancellationToken cancellationToken)
    {
        var prepared = context.Prepared;
        var run = await executor.RunObservedAsync(
            prepared.Agent, prepared.Session, context.Prompt, context.CallKind,
            PlannerPrompts.PlannerCompactionMarker, CompactionRole.Planner,
            includeScopeTotal: true, cancellationToken,
            // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
            onCompactionDetected: _ => context.Distribution.Forget());
        return new PlannerResponse(AgentResponseText.ExtractFinalText(run.Response), run.Usage);
    }
}
