using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;

namespace Agent.Runners.Dummy.Worker;

internal sealed class DummyWorkerKnowledgeMiddleware(KnowledgeDistributor distributor)
    : ITurnMiddleware<DummyWorkerTurnContext, ExecutionResult>
{
    public Task<ExecutionResult> InvokeAsync(
        DummyWorkerTurnContext context, TurnDelegate<DummyWorkerTurnContext, ExecutionResult> next,
        CancellationToken cancellationToken)
    {
        context.KnowledgeLength = distributor.KnowledgeSectionFor(
            KnowledgeRole.Worker, context.Distribution, context.Prepared.GoalVersion).Length;
        return next(context, cancellationToken);
    }
}
