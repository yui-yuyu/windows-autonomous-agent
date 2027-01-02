namespace Agent.Tests;

public class FrontDeskTests
{
    [Fact]
    public async Task ChatAddsGoalShowsProgressAndDiscardsBothRunnersOnArchive()
    {
        using var agent = new TestAgent();
        var desk = agent.CreateDesk();
        desk.RegisterAdapter(new Screen());
        await desk.SendAsync("ゴール追加: 調査", TestContext.Current.CancellationToken);
        var framework = Assert.Single(agent.Engine.State.Frameworks);
        await agent.Engine.RunOneCycleAsync(TestContext.Current.CancellationToken);
        var runners = agent.Runners.FrameworkRunners;
        var planner = runners.PlannerFor(framework);
        var worker = runners.WorkerFor(framework);

        Assert.Contains("調査", (await desk.SendAsync("状況", TestContext.Current.CancellationToken)).ReplyText);
        await desk.SendAsync("アーカイブ: 調査", TestContext.Current.CancellationToken);

        Assert.Equal(GoalFrameworkStatus.Archived, framework.Status);
        Assert.NotSame(planner, runners.PlannerFor(framework));
        Assert.NotSame(worker, runners.WorkerFor(framework));
    }

    [Fact]
    public async Task ReportAppearsOnceOnScreenWithoutStartingOrResettingChatSession()
    {
        using var agent = new TestAgent(withKnowledge: true);
        var desk = agent.CreateDesk();
        var screen = new Screen();
        desk.RegisterAdapter(screen);
        var operations = new List<string>();
        var unchanged = new List<bool>();
        agent.Events.ApiCallMeasured += call => operations.Add(call.Operation);
        agent.Events.KnowledgeDistributed += info => unchanged.Add(info.Unchanged);

        await desk.SendAsync("こんにちは", TestContext.Current.CancellationToken);
        await desk.DeliverLoopErrorAsync("停止理由", TestContext.Current.CancellationToken);
        await desk.SendAsync("状況", TestContext.Current.CancellationToken);

        Assert.Equal(["窓口チャット", "報告配達文生成", "窓口チャット"], operations);
        Assert.Equal([false, true], unchanged);
        Assert.Equal(3, screen.Posts.Count);
        Assert.Contains("停止理由", screen.Posts[1]);
        Assert.Equal(["こんにちは", screen.Posts[0], screen.Posts[1], "状況", screen.Posts[2]],
            desk.HistoryFor(ConversationOrigin.Screen()).Select(m => m.Text));
    }

    [Theory]
    [InlineData(InboxEventStatus.Processing, OutboxMessageStatus.Delivering)]
    [InlineData(InboxEventStatus.Pending, OutboxMessageStatus.Pending)]
    public async Task RestartRetriesInboxAndOutboxOnceKeepingAttemptCounts(
        InboxEventStatus inboxStatus, OutboxMessageStatus outboxStatus)
    {
        var state = new AgentState();
        var inbox = new InboxEvent
        {
            Kind = InboxEventKind.ConversationMessage, Text = "状況", DedupKey = "in",
            Status = inboxStatus, AttemptCount = 1, NextAttemptAt = DateTimeOffset.MaxValue
        };
        var outbox = new OutboxMessage
        {
            Text = "配達待ち", DedupKey = "out", Status = outboxStatus,
            AttemptCount = 1, NextAttemptAt = DateTimeOffset.MaxValue
        };
        state.InboxEvents.Add(inbox);
        state.OutboxMessages.Add(outbox);
        using var agent = new TestAgent(state);
        var desk = agent.CreateDesk();
        var screen = new Screen();
        desk.RegisterAdapter(screen);

        await desk.ResumePendingAsync(TestContext.Current.CancellationToken);
        await desk.ResumePendingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(InboxEventStatus.Completed, inbox.Status);
        Assert.Equal(2, inbox.AttemptCount);
        Assert.Equal(OutboxMessageStatus.Delivered, outbox.Status);
        Assert.Equal(2, outbox.AttemptCount);
        var reply = Assert.Single(state.OutboxMessages, m => m.Id == inbox.OutboxMessageId);
        Assert.Equal(["配達待ち", reply.Text], screen.Posts);
        Assert.Equal(["状況", reply.Text], state.ChatHistory.Select(m => m.Text));
    }

    internal sealed class Screen : IConversationAdapter
    {
        public List<string> Posts { get; } = [];
        public string ChannelId => ConversationChannels.ScreenChannelId;

        public Task<IReadOnlyList<InboundConversationMessage>> PollAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InboundConversationMessage>>([]);

        public Task PostAsync(string participantId, string text,
            CancellationToken cancellationToken = default, string? dedupKey = null)
        {
            Posts.Add(text);
            return Task.CompletedTask;
        }
    }
}
