using Agent.Core.Engine.Runners.Maf;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;

namespace Agent.Core.Engine.Runners.Worker.Maf;

internal static class WorkerTurnPipelineFactory
{
    internal static WorkerRunner Create(
        AgentSettings settings, GoalFramework framework, IAgentCallObserver observer,
        AgentCallExecutor executor, KnowledgeDistributor distributor,
        WorkerAgentFactory agentFactory, WorkerSession session)
    {
        ITurnMiddleware<WorkerTurnContext, ExecutionResult>[] middlewares =
        [
            new TimingMiddleware(),
            new WorkerSessionMiddleware(session, agentFactory, observer),
            new KnowledgeMiddleware(distributor),
        ];
        var handler = new WorkerTurnHandler(settings, executor, framework);
        return new WorkerRunner(framework, TurnPipeline.Compose(handler.HandleAsync, middlewares));
    }
}
