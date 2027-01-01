using Agent.Core.Engine.Runners.Shared;

namespace Agent.Runners.Maf.Shared;

internal sealed class TimingMiddleware<TContext, TResult>(AgentCallKind callKind)
    : ITurnMiddleware<TContext, TResult>
{
    public async Task<TResult> InvokeAsync(
        TContext context, TurnDelegate<TContext, TResult> next,
        CancellationToken cancellationToken)
    {
        using var timingScope = callKind.BeginTimingScope();
        return await next(context, cancellationToken);
    }
}
