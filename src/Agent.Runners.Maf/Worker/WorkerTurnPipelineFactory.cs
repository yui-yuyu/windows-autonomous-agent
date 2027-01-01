using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Worker;

internal static class WorkerTurnPipelineFactory
{
    internal static WorkerRunner Create(
        AgentSettings settings, GoalFramework framework, IAgentCallObserver observer,
        AgentCallExecutor executor, KnowledgeDistributor distributor,
        WorkerAgentFactory agentFactory, WorkerSession session)
    {
        ITurnMiddleware<WorkerTurnContext, ExecutionResult>[] middlewares =
        [
            new TimingMiddleware<WorkerTurnContext, ExecutionResult>(AgentCallKind.WorkerExecuteNew),
            new WorkerSessionMiddleware(session, agentFactory, observer),
            new KnowledgeMiddleware(distributor),
        ];
        var handler = new WorkerTurnHandler(settings, executor, framework);
        return new WorkerRunner(framework, TurnPipeline.Compose(handler.HandleAsync, middlewares));
    }
}
