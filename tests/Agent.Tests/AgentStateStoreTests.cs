using Agent.Core.Models;
using Agent.Core.State;

namespace Agent.Tests;

public sealed class AgentStateStoreTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string StatePath => Path.Combine(_temp.FullName, "state.json");

    public void Dispose() => _temp.Delete(recursive: true);
    private async Task WriteLegacyStateAsync(string? pointer, CancellationToken token)
    {
        var store = new AgentStateStore(StatePath);
        var state = (await store.LoadAsync(token)).State;
        state.ActiveFrameworkId = pointer;
        state.Frameworks.AddRange([
            new() { Id = "A", Goal = new() { Status = LongTermGoalStatus.Draft } },
            new() { Id = "B", Status = GoalFrameworkStatus.Active, PendingRetryGoalId = "retry" },
            new() { Id = "C", Status = GoalFrameworkStatus.Active, PendingAttentionCycleNumber = 3 },
            new() { Id = "D", Status = GoalFrameworkStatus.Archived },
            new() { Id = "E", Status = GoalFrameworkStatus.Active, Goal = new() { Status = LongTermGoalStatus.Achieved } },
            new() { Id = "F", Status = GoalFrameworkStatus.Achieved },
        ]);
        Assert.Equal(StateSaveResult.Saved, await store.SaveAsync(state, token));
    }

    [Fact]
    public async Task RestoreKeepsOnlySelectedActiveAcrossRestartAndSwitch()
    {
        var token = TestContext.Current.CancellationToken;
        await WriteLegacyStateAsync("C", token);
        var first = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.NotNull(first.RecoveryNotice);
        var restored = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.Null(restored.RecoveryNotice);
        var state = restored.State;
        Assert.Equal(first.State.LastUpdatedAt, state.LastUpdatedAt);
        Assert.False(state.IsPaused);
        Assert.Equal("C", state.ActiveFrameworkId);
        Assert.Equal(3, state.ActiveFramework!.PendingAttentionCycleNumber);
        Assert.Equal("retry", state.FindFramework("B")!.PendingRetryGoalId);
        Assert.Equal(GoalFrameworkStatus.Suspended, state.FindFramework("B")!.Status);
        Assert.Equal(LongTermGoalStatus.Suspended, state.FindFramework("B")!.Goal.Status);
        Assert.Equal(GoalFrameworkStatus.Archived, state.FindFramework("D")!.Status);
        Assert.Equal(GoalFrameworkStatus.Achieved, state.FindFramework("E")!.Status);
        Assert.Equal(LongTermGoalStatus.Achieved, state.FindFramework("F")!.Goal.Status);
        using var agent = new TestAgent(state);
        await agent.Engine.SwitchFrameworkAsync("A", token);
        Assert.Equal("A", Assert.Single(state.Frameworks, f => f.Status == GoalFrameworkStatus.Active).Id);
        Assert.Equal("A", Assert.Single(state.Frameworks, f => f.Goal.Status == LongTermGoalStatus.Active).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("A")]
    [InlineData("D")]
    [InlineData("E")]
    [InlineData("F")]
    public async Task AmbiguousSelectionPersistsPauseWithoutChoosingAnother(string? pointer)
    {
        var token = TestContext.Current.CancellationToken;
        await WriteLegacyStateAsync(pointer, token);
        var first = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.Contains("一時停止", first.RecoveryNotice);
        var second = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.Null(second.RecoveryNotice);
        Assert.True(second.State.IsPaused);
        Assert.Null(second.State.ActiveFrameworkId);
        Assert.DoesNotContain(second.State.Frameworks, f => f.Status == GoalFrameworkStatus.Active
            || f.Goal.Status == LongTermGoalStatus.Active);
    }

    [Fact]
    public async Task FailedRepairSaveBlocksLoopAndDirectCycleAndPreservesOriginal()
    {
        var token = TestContext.Current.CancellationToken;
        await WriteLegacyStateAsync("B", token);
        var original = await File.ReadAllTextAsync(StatePath, token);
        Directory.CreateDirectory(StatePath + ".tmp");
        var store = new AgentStateStore(StatePath);
        var loaded = await store.LoadAsync(token);
        Assert.Contains("保存できない", loaded.RecoveryNotice);
        Assert.False(store.CanSave);
        using var agent = new TestAgent(loaded.State, canRun: () => store.CanSave);
        agent.Engine.StartLoop();
        Assert.False(agent.Engine.IsLoopRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.Engine.RunOneCycleAsync(token));
        Assert.Equal(StateSaveResult.Blocked, await store.SaveAsync(loaded.State, token));
        Assert.Equal(original, await File.ReadAllTextAsync(StatePath, token));
    }


    [Fact]
    public async Task SaveBeforeLoadLeavesOriginalUntouched()
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(StatePath, "original", token);
        var store = new AgentStateStore(StatePath);

        Assert.Equal(StateSaveResult.Blocked, await store.SaveAsync(new(), token));
        Assert.Equal("original", await File.ReadAllTextAsync(StatePath, token));
        Assert.False(File.Exists(StatePath + ".tmp"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.SaveAsync(new(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task ReadFailureStopsIntakePendingWorkAndLoop()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(StatePath);
        var store = new AgentStateStore(StatePath);
        var loaded = await store.LoadAsync(token);
        Assert.Equal(StateLoadStatus.ReadFailed, loaded.Status);
        using var agent = new TestAgent(loaded.State, canRun: () => store.CanSave);
        var desk = agent.CreateDesk();
        var pending = new InboxEvent { Status = InboxEventStatus.Processing };
        loaded.State.InboxEvents.Add(pending);

        await desk.ResumePendingAsync(token);
        var rejected = await desk.EnqueueConversationAsync(
            ConversationOrigin.Screen(), "依頼", cancellationToken: token);
        Assert.Equal(InboxEventStatus.Rejected, rejected.Status);
        Assert.Contains("再起動", rejected.LastError);
        await Assert.ThrowsAsync<InvalidOperationException>(() => desk.SendAsync("依頼", token));
        Assert.Same(pending, Assert.Single(loaded.State.InboxEvents));
        Assert.Equal(InboxEventStatus.Processing, pending.Status);
        Assert.Empty(loaded.State.ChatHistory);
        try
        {
            agent.Engine.StartLoop();
            Assert.False(agent.Engine.IsLoopRunning);
        }
        finally
        {
            await agent.Engine.StopLoopAsync();
        }
    }

    [Fact]
    public async Task SaveIoFailureIsDistinctFromBlocked()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new AgentStateStore(StatePath);
        var loaded = await store.LoadAsync(token);
        await File.WriteAllTextAsync(StatePath + ".tmp", "occupied", token);
        using (var locked = File.Open(StatePath + ".tmp", FileMode.Open, FileAccess.Write, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(loaded.State, token));
        }
        Assert.Equal(StateSaveResult.Saved, await store.SaveAsync(loaded.State, token));
    }

    [Fact]
    public async Task BlockedPersistRejectsEnqueueWithoutLeavingPendingWork()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new AgentStateStore(StatePath);
        using var agent = new TestAgent();
        var actions = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var desk = new FrontDeskService(agent.Runners.CreateFrontDesk(actions), agent.Engine,
            actions, () => store.SaveAsync(agent.Engine.State, token));

        var item = await desk.EnqueueConversationAsync(
            ConversationOrigin.Screen(), "依頼", cancellationToken: token);
        Assert.Equal(InboxEventStatus.Rejected, item.Status);
        Assert.Empty(agent.Engine.State.InboxEvents);
        Assert.False(File.Exists(StatePath));
    }

    [Theory]
    [InlineData("{", StateLoadStatus.Invalid)]
    [InlineData("{\"totalTokens\":42}", StateLoadStatus.Invalid)]
    [InlineData("{\"frameworks\":null}", StateLoadStatus.Invalid)]
    [InlineData(" \r\n\t", StateLoadStatus.Blank)]
    public async Task UnusableFileIsPreservedAcrossSaves(string content, StateLoadStatus expected)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(StatePath, content, token);
        var store = new AgentStateStore(StatePath);
        var result = await store.LoadAsync(token);

        Assert.Equal(expected, result.Status);
        Assert.NotNull(result.BackupPath);
        Assert.Equal(content, await File.ReadAllTextAsync(result.BackupPath, token));
        Assert.Equal(0, result.State.TotalTokens);
        result.State.TotalTokens = 17;
        Assert.Equal(StateSaveResult.Saved, await store.SaveAsync(result.State, token));
        var restored = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.Equal(StateLoadStatus.Restored, restored.Status);
        Assert.Equal(17, restored.State.TotalTokens);
        Assert.Equal(content, await File.ReadAllTextAsync(result.BackupPath, token));
    }

    [Fact]
    public async Task ReadFailureBlocksSavesEvenAfterPathBecomesWritable()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(StatePath);
        var store = new AgentStateStore(StatePath);
        var result = await store.LoadAsync(token);
        Assert.Equal(StateLoadStatus.ReadFailed, result.Status);

        Assert.Equal(StateSaveResult.Blocked, await store.SaveAsync(result.State, token));
        Assert.True(Directory.Exists(StatePath));
        Directory.Delete(StatePath);
        await File.WriteAllTextAsync(StatePath, "original", token);
        Assert.Equal(StateSaveResult.Blocked, await store.SaveAsync(result.State, token));
        Assert.Equal("original", await File.ReadAllTextAsync(StatePath, token));
    }

    [Fact]
    public async Task FailedBackupKeepsOriginalInPlace()
    {
        // 原本と .tmp は作成可能だが、バックアップ名だけが 255 文字を超える。
        var path = Path.Combine(_temp.FullName, new string('a', 210));
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "{", token);
        var store = new AgentStateStore(path);
        var result = await store.LoadAsync(token);
        Assert.Equal(StateLoadStatus.Invalid, result.Status);
        Assert.Null(result.BackupPath);
        Assert.NotNull(result.Error);
        Assert.Equal(StateSaveResult.Blocked, await store.SaveAsync(result.State, token));
        Assert.Equal("{", await File.ReadAllTextAsync(path, token));
    }

    [Fact]
    public async Task SavedTotalsSurviveFurtherAddsAndRoundTrip()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new AgentStateStore(StatePath);
        var state = (await store.LoadAsync(token)).State;
        var delta = new TokenUsage(7, 2, 10, 3, 1);
        state.AddUsage(delta);
        var copy = state.ShallowCopyForSave();
        state.AddUsage(delta);
        Assert.Equal(StateSaveResult.Saved, await store.SaveAsync(copy, token));
        Assert.Equal(delta, (await store.LoadAsync(token)).State.GetUsageSnapshot());
    }
}
