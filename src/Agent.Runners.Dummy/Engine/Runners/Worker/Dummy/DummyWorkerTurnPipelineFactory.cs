using Agent.Core.Engine.Runners.Dummy;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Worker.Dummy;

internal static class DummyWorkerTurnPipelineFactory
{
    internal static DummyWorkerRunner Create(
        AgentSettings settings, GoalFramework framework, IAgentCallObserver observer,
        DummyCallMeasurement measurement, KnowledgeDistributor distributor,
        ToolSetup? toolSetup, DummyWorkerSession session)
    {
        ITurnMiddleware<DummyWorkerTurnContext, ExecutionResult>[] middlewares =
        [
            new DummyWorkerSessionMiddleware(session, settings, toolSetup),
            new DummyWorkerKnowledgeMiddleware(distributor),
        ];
        var handler = new DummyWorkerTurnHandler(observer, measurement, framework);
        return new DummyWorkerRunner(framework, TurnPipeline.Compose(handler.HandleAsync, middlewares));
    }
}
