using Agent.Core.State;

namespace Agent.Tests;

public sealed class ExecutionRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string FileName(string name) => Path.Combine(_root.FullName, name);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _root.Delete(recursive: true);

    private static GoalCycleEngine CreateEngine(TestAgent agent, Func<Task<StateSaveResult>> save) =>
        new(agent.Runners.FrameworkRunners, agent.Runners.Verifier, agent.Runners.Curator,
            agent.Events, agent.Engine.State, frameworksRoot: agent.Engine.FrameworksRoot, persistExecution: save);

    [Fact]
    public async Task OnlyPlannedSnapshotResumesSameRunAndGoal()
    {
        using var agent = new TestAgent();
        var framework = agent.Engine.AddFramework("調査", null, null);
        var store = new AgentStateStore(FileName("state"));
        await store.LoadAsync(Token);
        var engine = CreateEngine(agent, async () =>
        {
            var result = await store.SaveAsync(agent.Engine.State, Token);
            File.Copy(FileName("state"), FileName(framework.Execution!.Stage.ToString()));
            return result;
        });
        await engine.RunOneCycleAsync(Token);
        var id = Assert.Single(framework.ShortTermGoals).Id;
        var run = framework.Execution!;
        var published = await store.LoadAsync(Token);
        Assert.Equal(ExecutionStatus.Completed, published.State.ActiveFramework!.Execution!.Status);

        var planned = await new AgentStateStore(FileName("Planned")).LoadAsync(Token);
        using var resumed = new TestAgent(planned.State);
        var active = planned.State.ActiveFramework!;
        Assert.Equal(ShortTermGoalStatus.Interrupted, Assert.Single(active.ShortTermGoals).Status);
        await resumed.Engine.RunOneCycleAsync(Token);
        Assert.Equal(id, Assert.Single(active.ShortTermGoals).Id);
        Assert.Equal(run.RunId, active.Execution!.RunId);
        Assert.NotEqual(run.AttemptId, active.Execution.AttemptId);
        Assert.Single(active.Reports);

        foreach (var stage in new[] { "Executing", "DirectionChecking", "Evaluating", "Reporting" })
            await AssertReviewRequiredAsync(stage, id);
    }

    private async Task AssertReviewRequiredAsync(string stage, string id)
    {
        var interrupted = new AgentStateStore(FileName(stage));
        for (var i = 0; i < 2; i++)
        {
            var restored = await interrupted.LoadAsync(Token);
            using var blocked = new TestAgent(restored.State);
            var target = restored.State.ActiveFramework!;
            Assert.True(target.Execution!.OutcomeUnknown);
            Assert.True(blocked.Engine.IsAwaitingSupervisorResponse);
            await Assert.ThrowsAsync<InvalidOperationException>(() => blocked.Engine.RunOneCycleAsync(Token));
            Assert.Equal(id, Assert.Single(target.ShortTermGoals).Id);
            Assert.Empty(target.Reports);
            if (stage == "Executing") Assert.Empty(target.Notes);
        }
    }

    [Fact]
    public async Task ChangedVersionBlocksResumeAndRepairMustBeDurable()
    {
        using var agent = new TestAgent();
        var framework = agent.Engine.AddFramework("調査", null, null);
        var goal = new ShortTermGoal { Status = ShortTermGoalStatus.Running };
        framework.ShortTermGoals.Add(goal);
        framework.Execution = new(framework.Id, framework.Goal.Version, goal.Id, 1, Guid.NewGuid(),
            Guid.NewGuid(), null, ExecutionStage.Planned, ExecutionStatus.Running);
        framework.Goal.Version++;
        var store = new AgentStateStore(FileName("state"));
        await store.LoadAsync(Token);
        await store.SaveAsync(agent.Engine.State, Token);
        var obstacle = Directory.CreateDirectory(FileName("state.tmp"));
        var failed = await store.LoadAsync(Token);
        Assert.False(store.CanSave);
        Assert.NotNull(failed.Error);
        obstacle.Delete();
        var loaded = await store.LoadAsync(Token);
        Assert.True(store.CanSave);
        using var restored = new TestAgent(loaded.State);
        Assert.True(restored.Engine.IsAwaitingSupervisorResponse);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restored.Engine.RunOneCycleAsync(Token));
    }

    [Fact]
    public async Task LegacyRunningRequiresReviewEvenWithRetry()
    {
        using var agent = new TestAgent();
        var framework = agent.Engine.AddFramework("調査", null, null);
        var goal = new ShortTermGoal { Status = ShortTermGoalStatus.Running };
        framework.ShortTermGoals.Add(goal);
        framework.PendingRetryGoalId = goal.Id;
        var store = new AgentStateStore(FileName("state"));
        await store.LoadAsync(Token);
        await store.SaveAsync(agent.Engine.State, Token);
        var loaded = await store.LoadAsync(Token);
        using var restored = new TestAgent(loaded.State);
        Assert.True(restored.Engine.IsAwaitingSupervisorResponse);
        Assert.Equal(ShortTermGoalStatus.Interrupted, Assert.Single(loaded.State.ActiveFramework!.ShortTermGoals).Status);
        Assert.Contains("Interrupted", await File.ReadAllTextAsync(FileName("state"), Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAndSaveFailureAreTerminalBeforeWorker(bool cancel)
    {
        using var agent = new TestAgent();
        var framework = agent.Engine.AddFramework("調査", null, null);
        var store = new AgentStateStore(FileName("state"));
        await store.LoadAsync(Token);
        var engine = CreateEngine(agent, () => framework.Execution!.Stage == ExecutionStage.Executing
            && framework.Execution.Status == ExecutionStatus.Running && !cancel
            ? Task.FromResult(StateSaveResult.Failed) : store.SaveAsync(agent.Engine.State, Token));
        if (cancel)
        {
            engine.PhaseChanged += phase =>
            {
                if (phase.Phase == CyclePhase.Executing) engine.CancelCurrentActivity("中止");
            };
            Assert.Equal(ShortTermGoalStatus.Cancelled, (await engine.RunOneCycleAsync(Token)).Outcome);
        }
        else
            await Assert.ThrowsAsync<IOException>(() => engine.RunOneCycleAsync(Token));

        var loaded = await store.LoadAsync(Token);
        Assert.Null(loaded.RecoveryNotice);
        Assert.Equal(cancel ? ExecutionStatus.Cancelled : ExecutionStatus.Failed,
            loaded.State.ActiveFramework!.Execution!.Status);
        Assert.Empty(framework.Notes);
    }
}
