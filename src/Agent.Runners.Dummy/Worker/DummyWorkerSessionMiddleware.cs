using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Runners.Dummy.Worker;

internal sealed class DummyWorkerSessionMiddleware(
    DummyWorkerSession session, AgentSettings settings, ToolSetup? toolSetup)
    : ITurnMiddleware<DummyWorkerTurnContext, ExecutionResult>
{
    public Task<ExecutionResult> InvokeAsync(
        DummyWorkerTurnContext context, TurnDelegate<DummyWorkerTurnContext, ExecutionResult> next,
        CancellationToken cancellationToken) =>
        session.Gate.RunAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var goal = context.Goal;
            var selection = WorkerToolSelection.Resolve(goal, settings.ResolvedSkillsRoot, toolSetup);
            if (selection.Infeasibility is { } declaration)
            {
                return declaration;
            }
            context.SetSession(session.LoadContext(goal), session.Gate.Distribution);
            var result = await next(context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            session.SaveContext(goal);
            return result;
        }, cancellationToken);
}
