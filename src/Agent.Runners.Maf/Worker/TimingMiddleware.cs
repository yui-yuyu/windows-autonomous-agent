using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;

namespace Agent.Runners.Maf.Worker;

internal sealed class TimingMiddleware
    : ITurnMiddleware<WorkerTurnContext, ExecutionResult>
{
    public async Task<ExecutionResult> InvokeAsync(
        WorkerTurnContext context, TurnDelegate<WorkerTurnContext, ExecutionResult> next,
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.WorkerExecuteNew.BeginTimingScope();
        return await next(context, cancellationToken);
    }
}
