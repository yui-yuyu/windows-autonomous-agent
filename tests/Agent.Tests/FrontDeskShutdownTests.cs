using Agent.App;
using Agent.Core.State;

namespace Agent.Tests;

public sealed class FrontDeskShutdownTests
{
    private sealed class BlockingAdapter : IConversationAdapter
    {
        public string ChannelId => ConversationChannels.ScreenChannelId;
        public int Posts;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<InboundConversationMessage>> PollAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InboundConversationMessage>>([]);

        public async Task PostAsync(string participantId, string text,
            CancellationToken cancellationToken = default, string? dedupKey = null)
        {
            Interlocked.Increment(ref Posts);
            Started.TrySetResult();
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    [Fact]
    public async Task StopWaitsForDeliveryCleanupAndPersistsPendingForRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory();
        var path = Path.Combine(temp.FullName, "state.json");
        var store = new AgentStateStore(path);
        var state = (await store.LoadAsync(token)).State;
        using var agent = new TestAgent(state);
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        int writes = 0;
        var desk = new FrontDeskService(agent.Runners.CreateFrontDesk(bridge),
            agent.Engine, bridge, () =>
            {
                Interlocked.Increment(ref writes);
                return store.SaveAsync(state, token);
            });
        var adapter = new BlockingAdapter();
        desk.RegisterAdapter(adapter);
        try
        {
            await desk.StartAsync(token);
            await desk.EnqueueConversationAsync(ConversationOrigin.Screen(), "こんにちは", cancellationToken: token);
            await adapter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            var stopping = desk.StopAsync();
            await adapter.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(stopping.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.SendAsync("追加", token));
            adapter.Release.SetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5), token);

            var count = writes;
            var restored = (await new AgentStateStore(path).LoadAsync(token)).State;
            Assert.Equal(OutboxMessageStatus.Pending, Assert.Single(restored.OutboxMessages).Status);
            Assert.Equal(InboxEventStatus.Completed, Assert.Single(restored.InboxEvents).Status);
            desk.RegisterAdapter(adapter);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.ResumePendingAsync(token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.DeliverLoopErrorAsync("停止後", token));
            await Task.Delay(1200, token); // 常駐ループの再確認間隔を超えても再配達しない
            Assert.Equal(1, adapter.Posts);
            Assert.Equal(count, writes);
        }
        finally
        {
            adapter.Release.TrySetResult();
            await desk.StopAsync();
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task StopWaitsForResumeSaveAndPreventsWorkerStart()
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new TestAgent();
        var bridge = new FrontDeskActionBridge(agent.Engine, agent.Runners.FrameworkRunners);
        var saving = new TaskCompletionSource<StateSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var desk = new FrontDeskService(agent.Runners.CreateFrontDesk(bridge),
            agent.Engine, bridge, () => saving.Task);
        var resume = desk.StartAsync(token);
        var stop = desk.StopAsync();
        Assert.False(stop.IsCompleted);
        saving.SetResult(StateSaveResult.Saved);
        await stop.WaitAsync(TimeSpan.FromSeconds(5), token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resume);
    }

    [Fact]
    public async Task FlushWaitsForPostedSaveBeforeFinalWrite()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var queue = new StateSaveQueue(async () =>
        {
            if (Interlocked.Increment(ref writes) == 1) await release.Task;
            return StateSaveResult.Saved;
        });
        var posted = queue.SaveAsync(TaskScheduler.Default);
        var flush = queue.FlushAndCloseAsync();
        Assert.False(flush.IsCompleted);
        release.SetResult();
        await flush.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(StateSaveResult.Saved, await posted);
        Assert.Equal(StateSaveResult.Blocked, await queue.SaveAsync());
        Assert.Equal(2, writes);
    }
}
