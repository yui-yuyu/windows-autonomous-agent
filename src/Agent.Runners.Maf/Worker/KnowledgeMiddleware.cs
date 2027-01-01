using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;

namespace Agent.Runners.Maf.Worker;

internal sealed class KnowledgeMiddleware(KnowledgeDistributor distributor)
    : ITurnMiddleware<WorkerTurnContext, ExecutionResult>
{
    public Task<ExecutionResult> InvokeAsync(
        WorkerTurnContext context, TurnDelegate<WorkerTurnContext, ExecutionResult> next,
        CancellationToken cancellationToken)
    {
        context.KnowledgeSection = distributor.KnowledgeSectionFor(
            KnowledgeRole.Worker, context.Distribution, context.Prepared.GoalVersion);
        return next(context, cancellationToken);
    }
}
