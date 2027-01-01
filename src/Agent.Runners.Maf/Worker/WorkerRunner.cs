using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;

namespace Agent.Runners.Maf.Worker;

internal sealed class WorkerRunner(
    GoalFramework framework, TurnDelegate<WorkerTurnContext, ExecutionResult> pipeline) : IWorkerRunner
{
    public string FrameworkId => framework.Id;

    public Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken) =>
        pipeline(new WorkerTurnContext(goal, feasibilityDirective), cancellationToken);
}
