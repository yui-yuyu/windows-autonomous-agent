namespace Agent.Tests;

public class FrameworkLifecycleTests
{
    private static void AssertActive(AgentState state, GoalFramework? expected)
    {
        Assert.Equal(expected?.Id, state.ActiveFrameworkId);
        Assert.Same(expected, state.Frameworks.SingleOrDefault(f => f.Status == GoalFrameworkStatus.Active));
        Assert.Same(expected, state.Frameworks.SingleOrDefault(f => f.Goal.Status == LongTermGoalStatus.Active));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScreenAndFrontDeskCompeteWhileCycleIsClosing(bool archive)
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var token = TestContext.Current.CancellationToken;
        var bridge = new FrontDeskActionBridge(engine, agent.Runners.FrameworkRunners);
        var first = engine.AddFramework("元", null, null);
        var next = engine.AddFramework("画面", null, null);
        var other = engine.AddFramework("窓口", null, null);
        Task<GoalFramework>? screen = null;
        Task<string>? desk = null;
        Task<GoalFramework>? competingArchive = null;
        // 同期通知が戻るまではサイクルが閉じないので、必ず待機中に競合する。
        engine.PhaseChanged += change =>
        {
            if (change.Phase != CyclePhase.Executing || screen != null) return;
            screen = archive ? engine.ArchiveFrameworkAsync(first.Id, token)
                             : engine.SwitchFrameworkAsync(next.Id, token);
            desk = bridge.SwitchGoalAsync(other.Id, token);
            competingArchive = engine.ArchiveFrameworkAsync(next.Id, token);
        };

        var report = await engine.RunOneCycleAsync(token);
        Assert.NotNull(screen);
        await screen;
        Assert.NotNull(desk);
        Assert.Contains("変更中", await desk);
        Assert.NotNull(competingArchive);
        await Assert.ThrowsAsync<InvalidOperationException>(() => competingArchive);
        Assert.Equal(ShortTermGoalStatus.Cancelled, report.Outcome);
        Assert.Same(report, Assert.Single(first.Reports));
        Assert.Empty(next.Reports);
        Assert.Empty(other.Reports);
        AssertActive(engine.State, archive ? null : next);
        Assert.Equal(archive ? GoalFrameworkStatus.Archived : GoalFrameworkStatus.Suspended, first.Status);
        await engine.SwitchFrameworkAsync(other.Id, token);
        AssertActive(engine.State, other);
    }

    [Fact]
    public async Task CancelledReopenLeavesVersionUntouchedAndReleasesReservation()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = engine.AddFramework("元", null, null);
        var next = engine.AddFramework("次", null, null);
        var version = next.Goal.Version;
        Task<GoalFramework>? reopen = null;
        engine.PhaseChanged += change =>
        {
            if (change.Phase != CyclePhase.Executing || reopen != null) return;
            reopen = engine.ReopenFrameworkAsync(next.Id, "変更", null, null, null, cancellationToken: stop.Token);
            stop.Cancel();
        };
        await engine.RunOneCycleAsync(token);
        Assert.NotNull(reopen);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopen);
        Assert.Equal(version, next.Goal.Version);
        Assert.Equal("次", next.Goal.Title);
        AssertActive(engine.State, first);
        await engine.ReopenFrameworkAsync(next.Id, "変更", null, null, null, cancellationToken: token);
        Assert.Equal(version + 1, next.Goal.Version);
        AssertActive(engine.State, next);
    }

    [Fact]
    public void ReservationBlocksCycleEvenAfterPreviousCycleHasEnded()
    {
        var state = new AgentState();
        var lifecycle = new FrameworkLifecycleCoordinator(state);
        var first = GoalFramework.Create("元", "", new GoalPurpose());
        var next = GoalFramework.Create("次", "", new GoalPurpose());
        lifecycle.Register(first);
        lifecycle.Register(next);
        var token = TestContext.Current.CancellationToken;
        using (var reservation = lifecycle.ReserveChange(next.Id, FrameworkLifecycleCoordinator.Change.Switch))
        {
            Assert.Null(lifecycle.BeginCycle(token, true, out _));
            Assert.Throws<InvalidOperationException>(() => lifecycle.BeginCycle(token, false, out _));
            lifecycle.Switch(reservation);
        }
        var cycle = lifecycle.BeginCycle(token, false, out _);
        Assert.NotNull(cycle);
        Assert.Same(next, cycle.Framework);
        lifecycle.EndCycle();
        cycle.Release();
        AssertActive(state, next);
    }

    [Fact]
    public void QueuedRunRespectsReservationAndNewlyActivatedGoal()
    {
        var state = new AgentState();
        var lifecycle = new FrameworkLifecycleCoordinator(state);
        var scheduled = GoalFramework.Create("定時", "", new GoalPurpose());
        var schedule = new GoalSchedule { FrameworkId = scheduled.Id };
        scheduled.ScheduleId = schedule.Id;
        lifecycle.Register(scheduled, schedule);
        var now = DateTimeOffset.Now;
        state.ScheduleQueue.Add(new ScheduledRunQueueItem
        {
            FrameworkId = scheduled.Id, ScheduleId = schedule.Id, ScheduledFor = now,
        });

        var stale = lifecycle.ReserveChange(scheduled.Id, FrameworkLifecycleCoordinator.Change.Switch);
        using (stale)
        {
            Assert.False(lifecycle.TryStartNextQueuedRun(now, []));
            Assert.Single(state.ScheduleQueue);
        }
        var normal = GoalFramework.Create("通常", "", new GoalPurpose());
        Assert.True(lifecycle.Register(normal));
        Assert.Throws<InvalidOperationException>(() => lifecycle.Switch(stale));
        Assert.False(lifecycle.TryStartNextQueuedRun(now, []));
        AssertActive(state, normal);
        lifecycle.Achieve(normal);
        Assert.True(lifecycle.TryStartNextQueuedRun(now, []));
        Assert.Empty(state.ScheduleQueue);
        AssertActive(state, scheduled);
    }
}
