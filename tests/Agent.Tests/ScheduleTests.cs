using Agent.Core.Tools;
using Agent.Core.State;

namespace Agent.Tests;

public class ScheduleTests
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(9));

    [Theory]
    [InlineData("月・水・金", "135")]
    [InlineData("平日", "12345")]
    [InlineData("毎日", "0123456")]
    [InlineData(" Mon / WEDNESDAY、金曜 月曜日 ", "135")]
    [InlineData("日曜日／Tues／Thurs", "024")]
    public void ParsesAllowedNames(string input, string expected)
    {
        var days = ScheduleCalculator.ParseDaysOfWeek(input);
        Assert.NotNull(days);
        Assert.Equal(expected, string.Concat(days.Select(day => (int)day)));
    }

    [Theory]
    [InlineData(-1, -1, null, 0)]
    [InlineData(-1, 0, 0, 7)]
    [InlineData(0, 0, null, 7)]
    [InlineData(0, 1, null, 7)]
    [InlineData(-1, 30241, 21, 28)]
    public void WeeklyBoundaries(int createdMinutes, int nowMinutes, int? dueDays, int nextDays)
    {
        var schedule = new GoalSchedule
        {
            CreatedAt = Monday.AddMinutes(createdMinutes),
            DaysOfWeek = [DayOfWeek.Monday],
        };
        var now = Monday.AddMinutes(nowMinutes);
        var due = ScheduleCalculator.DueOccurrence(schedule, now);
        Assert.Equal(dueDays.HasValue ? Monday.AddDays(dueDays.Value) : (DateTimeOffset?)null, due);
        Assert.Equal(Monday.AddDays(nextDays), ScheduleCalculator.NextFireAt(schedule, now));
        schedule.LastFiredScheduledFor = due;
        Assert.Null(ScheduleCalculator.DueOccurrence(schedule, now));
        schedule.Enabled = false;
        Assert.Null(ScheduleCalculator.NextFireAt(schedule, now));
        Assert.Null(ScheduleCalculator.DueOccurrence(schedule, Monday.AddDays(nextDays)));
    }

    [Theory]
    [InlineData("7", "09:00", null, null)]
    [InlineData("月,-1", "09:00", null, null)]
    [InlineData("平日,invalid", "09:00", null, null)]
    [InlineData("毎日,月", "09:00", null, null)]
    [InlineData("月", "24:00", "once", null)]
    [InlineData("月", "09:00", "unknown", null)]
    [InlineData(null, null, "weekly", "2026-12-15 09:00")]
    [InlineData("月", null, "once", "2026-12-15 09:00")]
    [InlineData(null, "09:00", "once", "2026-12-15 09:00")]
    [InlineData(null, null, "once", "2026-12-14 08:59")]
    [InlineData(null, null, "once", "2026-12-14 09:00")]
    [InlineData(null, null, "once", "invalid")]
    public async Task InvalidInputLeavesStateEmpty(string? days, string? time, string? repeat, string? at)
    {
        using var agent = new TestAgent(clock: () => Monday);
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var reply = await bridge.AddScheduleAsync("予定", null, new(), days, time, repeat, at,
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain("予定しました", reply);
        Assert.Empty(agent.Engine.State.Frameworks);
        Assert.Empty(agent.Engine.State.Schedules);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("once")]
    public async Task AddScheduleToolRegistersDatedOnce(string? recurrence)
    {
        using var agent = new TestAgent(clock: () => Monday);
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var tool = new AddScheduleTool(bridge, null);
        var reply = await tool.AddScheduleAsync("予定", onceAt: "2026-12-15 09:00",
            recurrence: recurrence, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("予定しました", reply);
        var schedule = Assert.Single(agent.Engine.State.Schedules);
        Assert.Equal(ScheduleRecurrence.Once, schedule.Recurrence);
        Assert.Equal(Monday.AddDays(1), schedule.OnceAt);
        Assert.Empty(schedule.DaysOfWeek);
    }

    [Theory]
    [InlineData(null, ScheduleRecurrence.Weekly)]
    [InlineData("weekly", ScheduleRecurrence.Weekly)]
    [InlineData("once", ScheduleRecurrence.Once)]
    public async Task AddScheduleToolRegistersWeekdayAndTime(string? recurrence, ScheduleRecurrence expected)
    {
        using var agent = new TestAgent(clock: () => Monday);
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var tool = new AddScheduleTool(bridge, null);
        var reply = await tool.AddScheduleAsync("予定", daysOfWeek: "火", timeOfDay: "10:30",
            recurrence: recurrence, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("予定しました", reply);
        var schedule = Assert.Single(agent.Engine.State.Schedules);
        Assert.Equal(expected, schedule.Recurrence);
        Assert.Null(schedule.OnceAt);
        Assert.Equal(DayOfWeek.Tuesday, Assert.Single(schedule.DaysOfWeek));
        Assert.Equal("10:30", schedule.TimeOfDay);
    }

    [Fact]
    public void DirectCallsValidateBeforeRegistration()
    {
        using var agent = new TestAgent(clock: () => Monday);
        var engine = agent.Engine;
        void Reject(ScheduleRecurrence repeat, DayOfWeek[] days, string time, DateTimeOffset? at = null)
            => Assert.ThrowsAny<ArgumentException>(() =>
                engine.AddSchedule("予定", null, null, repeat, days, time, at));

        Reject((ScheduleRecurrence)7, [DayOfWeek.Monday], "09:00");
        Reject(ScheduleRecurrence.Weekly, [DayOfWeek.Monday, (DayOfWeek)7], "09:00");
        Reject(ScheduleRecurrence.Once, [], "09:00");
        Reject(ScheduleRecurrence.Once, [DayOfWeek.Monday], "25:00");
        Reject(ScheduleRecurrence.Weekly, [], "", Monday.AddDays(1));
        Reject(ScheduleRecurrence.Once, [], "", Monday);
        Reject(ScheduleRecurrence.Once, [], "", Monday.AddTicks(-1));
        Reject(ScheduleRecurrence.Once, [DayOfWeek.Monday], "", Monday.AddDays(1));
        Reject(ScheduleRecurrence.Once, [], "09:00", Monday.AddDays(1));
        Assert.Empty(engine.State.Frameworks);
        Assert.Empty(engine.State.Schedules);
    }

    [Fact]
    public async Task RegistrationAndReplyUseSameInstant()
    {
        var reads = 0;
        using var agent = new TestAgent(clock: () => Monday.AddTicks(reads++ - 1));
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var reply = await bridge.AddScheduleAsync("予定", null, new(), null, null, null,
            "2026-12-14 09:00", TestContext.Current.CancellationToken);
        Assert.Contains("次回は 2026/12/14(月) 09:00", reply);
        Assert.Equal(1, reads);
        var schedule = Assert.Single(agent.Engine.State.Schedules);
        Assert.Equal(Monday.AddTicks(-1), schedule.CreatedAt);
        Assert.Equal(ScheduleRecurrence.Once, schedule.Recurrence);
        agent.Engine.CheckSchedules();
        Assert.Equal(Monday, Assert.Single(agent.Engine.State.ScheduleQueue).ScheduledFor);
    }

    [Fact]
    public async Task MissedRunsFireOnceAcrossRestartAndCancellationClearsQueue()
    {
        var now = Monday;
        using var agent = new TestAgent(clock: () => now);
        var engine = agent.Engine;
        var (schedule, _) = engine.AddSchedule("予定", null, null, ScheduleRecurrence.Weekly,
            [DayOfWeek.Monday], "9:00", null);
        Assert.Equal("09:00", schedule.TimeOfDay);
        engine.CheckSchedules();
        Assert.Empty(engine.State.ScheduleQueue);
        now = Monday.AddDays(22);
        engine.CheckSchedules();
        Assert.Equal(Monday.AddDays(21), Assert.Single(engine.State.ScheduleQueue).ScheduledFor);
        Assert.Equal(now, schedule.LastFiredAt);

        // 実行待ちを消費した後も保存した発火履歴で再発火を防ぐ。
        engine.State.ScheduleQueue.Clear();
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            var store = new AgentStateStore(path);
            await store.LoadAsync(token);
            Assert.Equal(StateSaveResult.Saved, await store.SaveAsync(engine.State, token));
            var loaded = await new AgentStateStore(path).LoadAsync(token);
            using var restarted = new TestAgent(loaded.State, clock: () => now);
            var resumed = restarted.Engine;
            resumed.CheckSchedules();
            Assert.Empty(resumed.State.ScheduleQueue);
            now = Monday.AddDays(28);
            resumed.CheckSchedules();
            resumed.CheckSchedules();
            Assert.Equal(now, Assert.Single(resumed.State.ScheduleQueue).ScheduledFor);
            var (cancelled, _) = resumed.CancelSchedule(schedule.Id);
            Assert.False(cancelled.Enabled);
            Assert.Equal(now, cancelled.CancelledAt);
            Assert.Empty(resumed.State.ScheduleQueue);
            now = now.AddDays(7);
            resumed.CheckSchedules();
            Assert.Empty(resumed.State.ScheduleQueue);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task WeekdayOnceDisablesOnlyWhenExecutionStarts()
    {
        var now = Monday.AddMinutes(-1);
        using var agent = new TestAgent(clock: () => now);
        var engine = agent.Engine;
        var (schedule, _) = engine.AddSchedule("調査", null, null, ScheduleRecurrence.Once,
            [DayOfWeek.Monday], "09:00", null);
        now = Monday;
        engine.CheckSchedules();
        Assert.True(schedule.Enabled);
        Assert.Single(engine.State.ScheduleQueue);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ScheduleChanged += () =>
        {
            if (!schedule.Enabled)
                started.TrySetResult();
        };
        try
        {
            engine.StartLoop();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            await engine.StopLoopAsync();
        }
        Assert.False(schedule.Enabled);
        Assert.Null(schedule.CancelledAt);
        now = Monday.AddDays(7);
        engine.CheckSchedules();
        Assert.Empty(engine.State.ScheduleQueue);
    }
}
