namespace Agent.Tests;

public class CycleTests
{
    [Fact]
    public async Task FirstCycleFinalizesReportBeforeCompletedAndPublication()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        var events = new List<string>();
        // PhaseChanged の購読例外はエンジンが捕捉するため、通知時の値を後で検証する。
        var snapshots = new List<(int Count, int Reports, CyclePhaseKind? LastPhase, long Total)>();
        engine.PhaseChanged += change =>
        {
            events.Add(change.Phase.ToString());
            if (change.Phase != CyclePhase.Completed)
            {
                return;
            }
            snapshots.Add((framework.CycleCount, framework.Reports.Count,
                framework.Reports.LastOrDefault()?.Phases.LastOrDefault()?.Kind, engine.State.TotalTokens));
        };
        CycleReport? published = null;
        engine.ReportProduced += report =>
        {
            published = report;
            events.Add("report");
        };

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["Assessing", "Proposing", "Executing", "DirectionChecking",
            "Updating", "Completed", "report"], events);
        Assert.Equal((1, 1, CyclePhaseKind.CycleResultReport, result.TotalTokens), Assert.Single(snapshots));
        Assert.Same(result, published);
        Assert.Equal(ShortTermGoalStatus.Completed, result.Outcome);
        Assert.Null(engine.PendingAttentionReport);
        Assert.False(engine.IsCycleRunning);
    }

    [Fact]
    public async Task ThirdCycleWaitsBeforePublishingThenRequestsAttentionAndBlocksNextCycle()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);
        await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);
        var events = new List<string>();
        engine.PhaseChanged += change =>
        {
            if (change.Phase == CyclePhase.WaitingForSupervisor)
            {
                events.Add($"waiting:{framework.PendingAttentionCycleNumber}");
            }
        };
        CycleReport? published = null;
        CycleReport? attention = null;
        engine.ReportProduced += report =>
        {
            published = report;
            events.Add("report");
        };
        engine.AttentionRequired += report =>
        {
            attention = report;
            events.Add("attention");
        };

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Same(result, engine.PendingAttentionReport);
        Assert.Same(result, published);
        Assert.Same(result, attention);
        Assert.Equal(CyclePhase.WaitingForSupervisor, engine.Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunOneCycleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(3, framework.Reports.Count);
        Assert.Equal(["waiting:3", "report", "attention"], events);
    }

    [Fact]
    public async Task SupervisorCancellationStoresOneCancelledReportBeforePublishing()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        var events = new List<(CyclePhase Phase, int Count, CycleReport? Published)>();
        engine.PhaseChanged += change =>
        {
            if (change.Phase == CyclePhase.Executing)
            {
                engine.CancelCurrentActivity("中断");
            }
            if (change.Phase == CyclePhase.Completed)
            {
                events.Add((engine.Phase, framework.Reports.Count, null));
            }
        };
        engine.ReportProduced += report => events.Add((engine.Phase, framework.CycleCount, report));

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ShortTermGoalStatus.Cancelled, result.Outcome);
        Assert.Same(result, Assert.Single(framework.Reports));
        Assert.Equal([(CyclePhase.Completed, 1, null), (CyclePhase.Completed, 1, result)], events);
        Assert.False(engine.IsCycleRunning);
        Assert.False(engine.IsAwaitingSupervisorResponse);
    }

    [Fact]
    public async Task ExternalCancellationPropagatesWithoutPublishingOrCountingCycle()
    {
        using var agent = new TestAgent();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        engine.PhaseChanged += change =>
        {
            if (change.Phase == CyclePhase.Executing) stop.Cancel();
        };
        var published = new List<CycleReport>();
        engine.ReportProduced += published.Add;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunOneCycleAsync(stop.Token));

        Assert.Empty(published);
        Assert.Empty(framework.Reports);
        Assert.Equal(0, framework.CycleCount);
        Assert.False(engine.IsCycleRunning);
    }
}
