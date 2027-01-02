global using Agent.Core.Engine.Cycle;
global using Agent.Core.Engine.FrontDesk;
global using Agent.Core.Engine.Runners;
global using Agent.Core.Models;
using Agent.Core.Knowledge;
using Agent.Runners.Dummy;

namespace Agent.Tests;

internal sealed class TestAgent : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public RunnerEventHub Events { get; } = new(null);
    public RunnerSet Runners { get; }
    public GoalCycleEngine Engine { get; }

    public TestAgent(AgentState? state = null, bool withKnowledge = false, Func<bool>? canRun = null,
        Func<DateTimeOffset>? clock = null)
    {
        KnowledgeStore? store = null;
        if (withKnowledge)
        {
            store = new KnowledgeStore(Path.Combine(root.FullName, "knowledge"));
            store.CreateCategory("sample", "調査", "資料", [KnowledgeRole.Planner, KnowledgeRole.Worker],
                "テスト用資料", KnowledgeRole.Curator);
        }
        Runners = DummyRunnerFactory.Create(Events, store);
        Engine = new GoalCycleEngine(Runners.FrameworkRunners, Runners.Verifier,
            Runners.Curator, Events, state ?? new AgentState(),
            clock: clock ?? (() => DateTimeOffset.UnixEpoch), frameworksRoot: root.FullName, canRun: canRun);
    }

    public FrontDeskService CreateDesk()
    {
        var actions = new FrontDeskActionBridge(Engine, Runners.FrameworkRunners);
        return new FrontDeskService(Runners.CreateFrontDesk(actions), Engine, actions)
        {
            UseBackgroundWorker = false
        };
    }

    public void Dispose() => root.Delete(recursive: true);
}
