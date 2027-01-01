using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;

namespace Agent.Core.Engine.Runners.Worker.Maf;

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
