using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Worker;

internal sealed class DummyWorkerRunner(
    GoalFramework framework, TurnDelegate<DummyWorkerTurnContext, ExecutionResult> pipeline) : IWorkerRunner
{
    public string FrameworkId => framework.Id;

    public Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken) =>
        pipeline(new DummyWorkerTurnContext(goal, feasibilityDirective), cancellationToken);
}
