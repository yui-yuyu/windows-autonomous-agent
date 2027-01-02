using Agent.Core.Engine.Runners.FrontDesk;

namespace Agent.Tests;

public class MailboxProcessorTests
{
    private sealed class Runner(int failures = 0) : IFrontDeskRunner
    {
        public List<string> Inputs { get; } = [];

        public Task<FrontDeskReply> ChatWithFrontDeskAsync(
            AgentState state, string userMessage, CyclePhase currentPhase,
            EngineRunState runState, string? loopError, ConversationContext conversation,
            CancellationToken cancellationToken)
        {
            Inputs.Add(userMessage);
            if (Inputs.Count <= failures) throw new IOException("受信失敗");
            return Task.FromResult(new FrontDeskReply("返答", TokenUsage.Zero));
        }
    }

    private sealed class Adapter(int failures = 0) : IConversationAdapter
    {
        public string ChannelId => ConversationChannels.ScreenChannelId;
        public List<string?> Keys { get; } = [];

        public Task<IReadOnlyList<InboundConversationMessage>> PollAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InboundConversationMessage>>([]);

        public Task PostAsync(string participantId, string text,
            CancellationToken cancellationToken = default, string? dedupKey = null)
        {
            Keys.Add(dedupKey);
            if (Keys.Count <= failures) throw new IOException("送信失敗");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task BatchStopsAtLimitAndAtDifferentChannel()
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new TestAgent();
        var runner = new Runner();
        var desk = new FrontDeskService(runner, agent.Engine) { UseBackgroundWorker = false };
        var adapter = new Adapter();
        desk.RegisterAdapter(adapter);
        var inputs = Enumerable.Range(1, FrontDeskService.MaxConversationBatchSize)
            .Select(i => i.ToString()).ToList();
        foreach (var text in inputs.Append("続き"))
            await desk.EnqueueConversationAsync(ConversationOrigin.Screen(), text, cancellationToken: token);
        var other = await desk.EnqueueConversationAsync(
            new ConversationOrigin { ChannelId = "unknown" }, "別入口", cancellationToken: token);
        await desk.EnqueueConversationAsync(ConversationOrigin.Screen(), "最後", cancellationToken: token);

        await desk.ProcessPendingAsync(token);

        Assert.Equal([string.Join("\n", inputs), "続き", "最後"], runner.Inputs);
        Assert.Equal(InboxEventStatus.Rejected, other.Status);
        Assert.Equal(3, adapter.Keys.Count);
    }

    [Theory]
    [InlineData(1, InboxEventStatus.Completed)]
    [InlineData(FrontDeskService.MaxInboxAttempts, InboxEventStatus.Failed)]
    public async Task InboxRetriesWithoutRepeatingHistory(int failures, InboxEventStatus expected)
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new TestAgent();
        var runner = new Runner(failures);
        var desk = new FrontDeskService(runner, agent.Engine) { UseBackgroundWorker = false };
        desk.RegisterAdapter(new Adapter());
        var item = await desk.EnqueueConversationAsync(
            ConversationOrigin.Screen(), "入力", cancellationToken: token);

        await desk.ProcessPendingAsync(token);
        while (item.Status == InboxEventStatus.Pending)
        {
            Assert.NotNull(item.NextAttemptAt);
            Assert.True(item.AttemptCount < FrontDeskService.MaxInboxAttempts);
            item.NextAttemptAt = DateTimeOffset.MinValue;
            await desk.ProcessPendingAsync(token);
        }

        Assert.Equal(expected, item.Status);
        Assert.Equal(Math.Min(failures + 1, FrontDeskService.MaxInboxAttempts), runner.Inputs.Count);
        Assert.Single(agent.Engine.State.ChatHistory, m => m.Role == ChatRole.Supervisor);
    }

    [Theory]
    [InlineData(1, OutboxMessageStatus.Delivered)]
    [InlineData(FrontDeskService.MaxOutboxAttempts, OutboxMessageStatus.Failed)]
    public async Task OutboxRetriesWithSameKeyWithoutRunningChatAgain(
        int failures, OutboxMessageStatus expected)
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new TestAgent();
        var runner = new Runner();
        var desk = new FrontDeskService(runner, agent.Engine) { UseBackgroundWorker = false };
        var adapter = new Adapter(failures);
        desk.RegisterAdapter(adapter);
        await desk.SendAsync("入力", token);
        var message = Assert.Single(agent.Engine.State.OutboxMessages);
        while (message.Status == OutboxMessageStatus.Pending)
        {
            Assert.NotNull(message.NextAttemptAt);
            Assert.True(message.AttemptCount < FrontDeskService.MaxOutboxAttempts);
            message.NextAttemptAt = DateTimeOffset.MinValue;
            await desk.ProcessPendingAsync(token);
        }

        Assert.Equal(expected, message.Status);
        Assert.Equal(Math.Min(failures + 1, FrontDeskService.MaxOutboxAttempts), adapter.Keys.Count);
        Assert.All(adapter.Keys, key => Assert.Equal(message.DedupKey, key));
        Assert.Single(runner.Inputs);
        Assert.Equal(2, agent.Engine.State.ChatHistory.Count);
    }

    [Fact]
    public async Task MissingAdapterCostsNoAttemptAndRestartDeliversOnce()
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new TestAgent();
        var desk = agent.CreateDesk();
        await desk.SendAsync("入力", token);
        await desk.StopAsync();
        var message = Assert.Single(agent.Engine.State.OutboxMessages);
        Assert.Equal(OutboxMessageStatus.Pending, message.Status);
        Assert.Equal(0, message.AttemptCount);
        Assert.NotNull(message.NextAttemptAt);

        var restarted = agent.CreateDesk();
        var adapter = new Adapter();
        restarted.RegisterAdapter(adapter);
        await restarted.StartAsync(token);
        await restarted.ProcessPendingAsync(token);

        Assert.Equal([message.DedupKey], adapter.Keys);
        Assert.Equal(OutboxMessageStatus.Delivered, message.Status);
        Assert.Equal(1, message.AttemptCount);
    }
}
