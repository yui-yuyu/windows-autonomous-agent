using Agent.Core.Engine.Runners.Verifier;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;

namespace Agent.Tests;

public class CycleTests
{
    [Fact]
    public async Task ExhaustedFeasibilitySkipsDirectionAndDoesNotChargeDeclarationTwice()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var cycle = new GoalCycleEngine.CycleExecutionContext(framework, stop);
        var goal = new ShortTermGoal();
        var usage = new TokenUsage(7, 3, 10);
        cycle.AttemptsUsage = usage;

        var judgment = await engine.JudgeFeasibilityAsync(cycle, goal,
            [new() { Target = "資料", Reason = "取得不可" }], engine.MaxFeasibilityRounds + 1, stop.Token);

        Assert.Null(judgment.Directive);
        Assert.Equal(GoalFeasibilityDecision.Escalated, judgment.Record.Decision);
        Assert.Same(judgment.Record, Assert.Single(goal.FeasibilityRecords));
        var work = new GoalCycleEngine.GoalExecution(
            new ExecutionResult(false, "申告", [], usage), [judgment.Record], true);
        var result = await engine.CheckDirectionAsync(cycle, goal, work, stop.Token);

        Assert.Null(result.Direction);
        Assert.Equal(ShortTermGoalStatus.Escalated, goal.Status);
        Assert.Equal(0, Assert.Single(cycle.Attempts).TotalTokens);
        Assert.Equal(usage, cycle.AttemptsUsage);
    }

    [Fact]
    public async Task EvaluationAndPlannerReportPrecedeTokenCommitAndPublication()
    {
        using var agent = new TestAgent();
        var framework = agent.Engine.AddFramework("調査", null, null);
        var engine = new GoalCycleEngine(agent.Runners.FrameworkRunners, new TestVerifier((_, _) => { }),
            agent.Runners.Curator, agent.Events, agent.Engine.State, frameworksRoot: agent.Engine.FrameworksRoot);
        var events = new List<string>();
        engine.PhaseRecorded += info =>
        {
            if (info.Record.Kind is CyclePhaseKind.RoadmapEvaluation or CyclePhaseKind.CycleResultReport)
            {
                events.Add($"{info.Record.Kind}:{framework.Reports.Count}:{engine.State.TotalTokens}");
            }
        };
        engine.TokenUsageUpdated += info =>
        {
            // ダミーの API 呼び出しによる使用量ゼロの途中通知を除く。
            if (info.TotalsToDate.TotalTokens > 0)
                events.Add($"tokens:{info.TotalsToDate.TotalTokens}:{framework.TotalTokens}:{engine.State.TotalTokens}");
        };
        engine.PhaseChanged += info =>
        {
            if (info.Phase == CyclePhase.Completed)
                events.Add("completed");
        };
        engine.ReportProduced += report => events.Add($"report:{report.TotalTokens}");

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["RoadmapEvaluation:0:0", "CycleResultReport:0:0",
            "tokens:10:10:10", "completed", "report:10"], events);
        Assert.Same(result, Assert.Single(framework.Reports));
        Assert.Equal(result.TotalTokens, result.Phases.Sum(phase => phase.TotalTokens));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, CyclePhaseKind.RoadmapEvaluation)]
    [InlineData(false, CyclePhaseKind.RoadmapEvaluation)]
    [InlineData(true, CyclePhaseKind.CycleResultReport)]
    [InlineData(false, CyclePhaseKind.CycleResultReport)]
    public async Task CancellationDuringReportingKeepsWorkAndChargesOnce(bool supervisor, CyclePhaseKind? after)
    {
        using var agent = new TestAgent();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var framework = agent.Engine.AddFramework("調査", null, null);
        var engine = new GoalCycleEngine(agent.Runners.FrameworkRunners, new TestVerifier((_, _) => { }),
            agent.Runners.Curator, agent.Events, agent.Engine.State, frameworksRoot: agent.Engine.FrameworksRoot);
        var published = new List<CycleReport>();
        engine.ReportProduced += published.Add;
        void Cancel()
        {
            if (supervisor) engine.CancelCurrentActivity("中断");
            else stop.Cancel();
        }
        engine.PhaseChanged += info =>
        {
            if (after is null && info.Phase == CyclePhase.Updating) Cancel();
        };
        engine.PhaseRecorded += info =>
        {
            if (info.Record.Kind == after) Cancel();
        };

        if (supervisor)
        {
            var report = await engine.RunOneCycleAsync(stop.Token);
            Assert.Same(report, Assert.Single(framework.Reports));
            Assert.Same(report, Assert.Single(published));
            var goal = Assert.Single(framework.ShortTermGoals);
            Assert.Equal(goal.Id, report.ShortTermGoalId);
            Assert.Equal(ShortTermGoalStatus.Cancelled, goal.Status);
            Assert.Equal(goal.Status, report.Outcome);
            Assert.NotEmpty(report.Attempts);
            Assert.Equal(10, report.TotalTokens);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunOneCycleAsync(stop.Token));
            Assert.Empty(framework.Reports);
            Assert.Empty(published);
            Assert.Equal(ShortTermGoalStatus.Completed, Assert.Single(framework.ShortTermGoals).Status);
        }
        Assert.Equal(1, framework.CycleCount);
        Assert.Equal(10, framework.TotalTokens);
        Assert.Equal(10, engine.State.TotalTokens);
        Assert.False(engine.IsCycleRunning);
    }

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

    private static void SetFinalStep(GoalFramework framework)
    {
        framework.Roadmap = new()
        {
            GoalId = framework.Goal.Id, GoalVersion = framework.Goal.Version,
            Steps = [new() { Order = 1, Title = "確認" }]
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    public async Task CancellationBlockedInLogWinsBeforeCommit(
        bool releaseAfterCycle, bool finalStep, bool scheduled = false)
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        if (finalStep) SetFinalStep(framework);
        if (scheduled)
        {
            framework.ScheduleId = "daily";
            framework.CurrentScheduleRunNumber = 2;
            framework.CurrentScheduleRunScheduledFor = DateTimeOffset.UnixEpoch;
        }
        var bridge = new FrontDeskActionBridge(engine, agent.Runners.FrameworkRunners);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var inLog = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var replied = new ManualResetEventSlim();
        Task<string>? reply = null;
        var published = new List<CycleReport>();
        engine.Log += message =>
        {
            if (!message.StartsWith("上司の介入により実行中", StringComparison.Ordinal)) return;
            inLog.Set();
            resume.Wait(token);
        };
        engine.PhaseRecorded += info =>
        {
            if (info.Record.Kind != CyclePhaseKind.CycleResultReport) return;
            reply = Task.Run(async () =>
            {
                try { return await bridge.CancelCurrentActivityAsync("中断", token); }
                finally { replied.Set(); }
            }, token);
            inLog.Wait(token);
        };
        engine.ReportProduced += published.Add;
        engine.PhaseChanged += change =>
        {
            if (releaseAfterCycle || change.Phase != CyclePhase.Completed) return;
            // 確定済み、かつサイクルの finally より前に窓口へ戻す。
            resume.Set();
            replied.Wait(token);
        };

        CycleReport result;
        try { result = await engine.RunOneCycleAsync(token); }
        finally { resume.Set(); }

        Assert.NotNull(reply);
        Assert.Contains("止める指示を出しました", await reply);
        Assert.Equal(ShortTermGoalStatus.Cancelled, result.Outcome);
        Assert.Same(result, Assert.Single(framework.Reports));
        Assert.Same(result, Assert.Single(published));
        Assert.Equal(1, framework.CycleCount);
        Assert.False(result.LongTermGoalAchieved);
        Assert.Equal(ShortTermGoalStatus.Cancelled, Assert.Single(framework.ShortTermGoals).Status);
        Assert.Equal(LongTermGoalStatus.Active, framework.Goal.Status);
        Assert.Equal(GoalFrameworkStatus.Active, framework.Status);
        Assert.Equal(result.TotalTokens, framework.TotalTokens);
        if (finalStep)
        {
            Assert.True(framework.Roadmap!.AllStepsCompleted);
            Assert.DoesNotContain("達成と判定", result.RoadmapNote);
        }
        if (scheduled)
        {
            Assert.Equal(2, framework.CurrentScheduleRunNumber);
            Assert.Equal(2, result.ScheduleRunNumber);
            Assert.Equal(DateTimeOffset.UnixEpoch, result.ScheduleScheduledFor);
            Assert.Null(framework.LastScheduleRunCompletedAt);
        }
        var desk = agent.CreateDesk();
        var screen = new FrontDeskTests.Screen();
        desk.RegisterAdapter(screen);
        await desk.DeliverCycleReportAsync(result, token);
        Assert.Empty(engine.State.InboxEvents);
        Assert.Empty(engine.State.OutboxMessages);
        Assert.Empty(screen.Posts);
        Assert.False(engine.IsCycleRunning);
    }

    [Fact]
    public async Task FrontDeskCancellationAfterCommitBeforePublicationExplainsCompletion()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        SetFinalStep(framework);
        var bridge = new FrontDeskActionBridge(engine, agent.Runners.FrameworkRunners);
        var token = TestContext.Current.CancellationToken;
        Task<string>? reply = null;
        engine.PhaseChanged += change =>
        {
            if (change.Phase == CyclePhase.Completed)
                reply = bridge.CancelCurrentActivityAsync("やっぱりいいや", token);
        };

        var report = await engine.RunOneCycleAsync(token);

        Assert.Equal(ShortTermGoalStatus.Completed, report.Outcome);
        Assert.Equal(ShortTermGoalStatus.Completed, Assert.Single(framework.ShortTermGoals).Status);
        Assert.Equal(LongTermGoalStatus.Achieved, framework.Goal.Status);
        Assert.Equal(GoalFrameworkStatus.Achieved, framework.Status);
        var desk = agent.CreateDesk();
        var screen = new FrontDeskTests.Screen();
        desk.RegisterAdapter(screen);
        await desk.DeliverCycleReportAsync(report, token);
        Assert.Equal(nameof(ReportDeliveryKind.Completed), Assert.Single(engine.State.InboxEvents).ReportKind);
        Assert.Equal(OutboxMessageKind.Completed, Assert.Single(engine.State.OutboxMessages).Kind);
        var delivered = Assert.Single(screen.Posts);
        Assert.Contains("依頼の作業が終わりました", delivered);
        Assert.DoesNotContain("中止", delivered);
        Assert.True(report.LongTermGoalAchieved);
        Assert.NotNull(reply);
        var message = await reply;
        Assert.Contains("すでに完了", message);
        Assert.Contains("中止できませんでした", message);
        Assert.Contains("完了報告", message);
        Assert.Equal(message, await bridge.CancelCurrentActivityAsync("中止", token));

        await engine.ReopenFrameworkAsync(framework.Id, null, null, "追加調査", null, cancellationToken: token);
        var idle = await bridge.CancelCurrentActivityAsync("中止", token);
        Assert.Contains("中止は適用されませんでした", idle);
        Assert.DoesNotContain("完了", idle);
    }

    [Fact]
    public async Task SupervisorCancellationStoresOneCancelledReportBeforePublishing()
    {
        using var agent = new TestAgent();
        var engine = agent.Engine;
        var framework = engine.AddFramework("調査", null, null);
        var bridge = new FrontDeskActionBridge(engine, agent.Runners.FrameworkRunners);
        Task<string>? reply = null;
        var events = new List<(CyclePhase Phase, int Count, CycleReport? Published)>();
        engine.PhaseChanged += change =>
        {
            if (change.Phase == CyclePhase.Executing)
            {
                reply = bridge.CancelCurrentActivityAsync("中断", TestContext.Current.CancellationToken);
            }
            if (change.Phase == CyclePhase.Completed)
            {
                events.Add((engine.Phase, framework.Reports.Count, null));
            }
        };
        engine.ReportProduced += report => events.Add((engine.Phase, framework.CycleCount, report));

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(reply);
        Assert.Contains("止める指示を出しました", await reply);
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

    private sealed class TestVerifier(Action<GoalFramework, CancellationToken> check) : IVerifierRunner
    {
        public Task<DirectionCheckResult> CheckDirectionAsync(
            GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
            CancellationToken cancellationToken)
        {
            check(framework, cancellationToken);
            return Task.FromResult(new DirectionCheckResult(
                true, default, "", "", "", new TokenUsage(7, 3, 10)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedCycleLeavesNoLiveStateForAnotherFramework(bool cancel)
    {
        using var agent = new TestAgent();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = agent.Engine.AddFramework("前回", null, null);
        var next = agent.Engine.AddFramework("次回", null, null);
        var verifier = new TestVerifier((framework, token) =>
        {
            if (framework == first)
            {
                agent.Events.OnKnowledgeDistributed(new KnowledgeDistributionInfo(
                    KnowledgeRole.Verifier, ["前回のみ"], false, DateTimeOffset.Now));
                agent.Events.OnApiCallCompleted(new TokenUsage(90, 9, 99));
                if (cancel) stop.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("検証中断");
            }
            agent.Events.OnApiCallCompleted(new TokenUsage(7, 3, 10));
        });
        var engine = new GoalCycleEngine(agent.Runners.FrameworkRunners, verifier, agent.Runners.Curator,
            agent.Events, agent.Engine.State, frameworksRoot: agent.Engine.FrameworksRoot);
        var reports = new List<CycleReport>();
        var progress = new List<long>();
        engine.ReportProduced += reports.Add;
        engine.TokenUsageUpdated += info => progress.Add(info.TotalsToDate.TotalTokens);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunOneCycleAsync(stop.Token));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunOneCycleAsync(stop.Token));

        Assert.False(engine.IsCycleRunning);
        Assert.Equal(99, progress.Last());
        progress.Clear();
        agent.Events.OnApiCallCompleted(new TokenUsage(1, 0, 1));
        Assert.Empty(progress);
        await engine.SwitchFrameworkAsync(next.Id, TestContext.Current.CancellationToken);

        var events = new List<string>();
        engine.PhaseChanged += info =>
        {
            if (info.Phase == CyclePhase.Assessing)
            {
                events.Add($"start:{info.CycleNumber}:{info.GoalTitle}");
                // 処理中に選択が変わっても、実行対象は変わらない。
                engine.State.ActiveFrameworkId = first.Id;
            }
            if (info.Phase == CyclePhase.Completed) events.Add("completed");
        };
        engine.PhaseRecorded += info =>
        {
            if (info.Record.Kind == CyclePhaseKind.CycleResultReport)
                events.Add($"phase:{next.Reports.Count}:{next.TotalTokens}");
        };
        engine.TokenUsageUpdated += info =>
            events.Add($"tokens:{info.TotalsToDate.TotalTokens}:{engine.State.TotalTokens}:{next.TotalTokens}");
        engine.ReportProduced += _ => events.Add("report");

        var result = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Empty(first.Reports);
        Assert.Equal(0, first.TotalTokens);
        Assert.Same(result, Assert.Single(next.Reports));
        Assert.Same(result, Assert.Single(reports));
        Assert.Equal(10, result.TotalTokens);
        Assert.Single(result.Attempts);
        Assert.DoesNotContain("前回のみ", result.Phases.SelectMany(p => p.KnowledgeCategories));
        Assert.Equal("start:1:", events.First());
        Assert.Contains("tokens:10:0:0", events);
        Assert.Equal(["phase:0:0", "tokens:10:10:10", "completed", "report"], events.TakeLast(4));
    }
}
