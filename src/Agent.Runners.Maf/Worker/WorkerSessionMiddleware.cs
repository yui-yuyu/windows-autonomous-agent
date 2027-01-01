using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;

namespace Agent.Runners.Maf.Worker;

internal sealed class WorkerSessionMiddleware(
    WorkerSession session, WorkerAgentFactory agentFactory, IAgentCallObserver observer)
    : ITurnMiddleware<WorkerTurnContext, ExecutionResult>
{
    public Task<ExecutionResult> InvokeAsync(
        WorkerTurnContext context, TurnDelegate<WorkerTurnContext, ExecutionResult> next,
        CancellationToken cancellationToken) =>
        session.Gate.RunAsync(async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var goal = context.Goal;
                var selection = agentFactory.ResolveTools(goal);
                if (selection.Infeasibility is { } declaration)
                {
                    return declaration;
                }
                var prepared = await session.LoadAsync(goal, selection, cancellationToken);
                prepared.Recorder.BeginNewAttempt();
                context.SetSession(prepared, session.Gate.Distribution);
                // 応答の解釈失敗も結果として保存する。結果の組み立て中の例外では保存しない。
                var projected = await next(context, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await session.SaveAsync(prepared, goal, cancellationToken);
                return projected;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                observer.OnDiagnosticLog(
                    $"ワーカーの実行でエラーのため、実行を止めます: {ex.Message}");
                throw;
            }
        }, cancellationToken);
}
