using Agent.Core.Engine.Runners.Shared;

namespace Agent.Core.Engine.Runners.Worker.Maf;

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
