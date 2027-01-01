using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Runners.Dummy.Shared;

namespace Agent.Runners.Dummy.Planner;

internal static class DummyPlannerTurnPipelineFactory
{
    internal static DummyPlannerRunner Create(
        KnowledgeDistributor distributor, DummyCallMeasurement measurement,
        GoalFramework framework, DummyPlannerSession session)
    {
        // Dummy はテキストへの変換を挟まず、操作ごとの戻り値をそのまま返す。
        TurnDelegate<DummyPlannerTurnContext<T>, T> Structured<T>() =>
            TurnPipeline.Compose<DummyPlannerTurnContext<T>, T>(
                new DummyPlannerTurnHandler<T>(measurement, framework).HandleAsync,
                [new DummyPlannerSessionMiddleware<T>(session),
                 new DummyPlannerKnowledgeMiddleware<T>(distributor, framework)]);

        var reporting = TurnPipeline.Compose<DummyPlannerTurnContext<TokenUsage>, TokenUsage>(
            new DummyPlannerTurnHandler<TokenUsage>(measurement, framework).HandleAsync,
            [new DummyPlannerSessionMiddleware<TokenUsage>(session)]);

        return new DummyPlannerRunner(session.FrameworkId,
            new DummyRoadmapCreation(framework, Structured<RoadmapCreationResult>()),
            new DummyRoadmapEvaluation(framework, Structured<RoadmapEvaluationResult>()),
            new DummyGoalProposals(framework, Structured<ProposalsResult>()),
            new DummyFeasibilityJudgment(framework, Structured<GoalFeasibilityJudgment>()),
            new DummyPlannerReports(reporting));
    }
}

internal sealed class DummyPlannerTurnContext<T>(
    AgentCallKind callKind, Func<Task<T>> respond, SupervisorInstruction? instruction = null)
{
    internal AgentCallKind CallKind => callKind;
    internal Func<Task<T>> Respond => respond;
    internal SupervisorInstruction? Instruction => instruction;
    internal KnowledgeDistributionState Distribution { get; set; } = null!;
    internal int KnowledgeChars { get; set; }
}

internal sealed class DummyPlannerSessionMiddleware<T>(DummyPlannerSession session)
    : ITurnMiddleware<DummyPlannerTurnContext<T>, T>
{
    public Task<T> InvokeAsync(
        DummyPlannerTurnContext<T> context, TurnDelegate<DummyPlannerTurnContext<T>, T> next,
        CancellationToken cancellationToken) =>
        session.Gate.RunAsync(async () =>
        {
            context.Distribution = session.Gate.Distribution;
            var result = await next(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);
}

internal sealed class DummyPlannerKnowledgeMiddleware<T>(
    KnowledgeDistributor distributor, GoalFramework framework)
    : ITurnMiddleware<DummyPlannerTurnContext<T>, T>
{
    public Task<T> InvokeAsync(
        DummyPlannerTurnContext<T> context, TurnDelegate<DummyPlannerTurnContext<T>, T> next,
        CancellationToken cancellationToken)
    {
        context.KnowledgeChars = distributor.KnowledgeSectionFor(
            KnowledgeRole.Planner, context.Distribution, framework.Goal.Version).Length;
        return next(context, cancellationToken);
    }
}

internal sealed class DummyPlannerTurnHandler<T>(DummyCallMeasurement measurement, GoalFramework framework)
{
    internal Task<T> HandleAsync(DummyPlannerTurnContext<T> context, CancellationToken cancellationToken)
    {
        measurement.Measure(context.CallKind, framework, context.KnowledgeChars,
            otherChars: context.Instruction?.Text.Length ?? 0);
        return context.Respond();
    }
}
