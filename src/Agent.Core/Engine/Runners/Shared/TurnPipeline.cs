namespace Agent.Core.Engine.Runners.Shared;

internal delegate Task<TResult> TurnDelegate<TContext, TResult>(
    TContext context, CancellationToken cancellationToken);

internal interface ITurnMiddleware<TContext, TResult>
{
    Task<TResult> InvokeAsync(
        TContext context, TurnDelegate<TContext, TResult> next,
        CancellationToken cancellationToken);
}

internal static class TurnPipeline
{
    /// <summary>先頭のミドルウェアから順に呼び出されるよう、終端から逆順に連結する。</summary>
    internal static TurnDelegate<TContext, TResult> Compose<TContext, TResult>(
        TurnDelegate<TContext, TResult> terminal,
        IEnumerable<ITurnMiddleware<TContext, TResult>> middlewares)
    {
        var pipeline = terminal;
        foreach (var middleware in middlewares.Reverse())
        {
            var next = pipeline;
            pipeline = (context, token) => middleware.InvokeAsync(context, next, token);
        }
        return pipeline;
    }
}
