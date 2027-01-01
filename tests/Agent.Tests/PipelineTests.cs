using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Runners.Dummy.FrontDesk;
using Agent.Runners.Dummy.Planner;
using Agent.Runners.Dummy.Worker;

namespace Agent.Tests;

public class PipelineTests
{
    [Fact]
    public async Task MiddlewareEntersInRegistrationOrderAndUnwindsInReverse()
    {
        var trace = new List<string>();
        var turn = TurnPipeline.Compose<List<string>, int>((log, _) =>
        {
            log.Add("handler");
            return Task.FromResult(42);
        }, [new Trace("session"), new Trace("knowledge")]);

        Assert.Equal(42, await turn(trace, TestContext.Current.CancellationToken));
        Assert.Equal(["+session", "+knowledge", "handler", "-knowledge", "-session"], trace);
    }

    private sealed class Trace(string name) : ITurnMiddleware<List<string>, int>
    {
        public async Task<int> InvokeAsync(List<string> log, TurnDelegate<List<string>, int> next,
            CancellationToken cancellationToken)
        {
            log.Add("+" + name);
            var result = await next(log, cancellationToken);
            log.Add("-" + name);
            return result;
        }
    }

    [Fact]
    public async Task DummyPipelinesDistributeKnowledgeBeforeMeasuringEachRole()
    {
        using var agent = new TestAgent(withKnowledge: true);
        var desk = agent.CreateDesk();
        var trace = new List<string>();
        agent.Events.KnowledgeDistributed += info => trace.Add(info.Role.ToString());
        agent.Events.ApiCallMeasured += call => trace.Add(call.Operation);

        await desk.SendAsync("ゴール追加: 調査", TestContext.Current.CancellationToken);
        await agent.Engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["Front", "窓口チャット", "Planner", "ロードマップ生成",
            "Planner", "提案", "Worker", "実行"], trace.Take(8));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlannerDiscardsUncommittedDistributionOnFailureOrCancellation(bool cancel)
    {
        var session = new DummyPlannerSession(GoalFramework.Create("調査", "", new()));
        var middleware = new DummyPlannerSessionMiddleware<int>(session);
        var context = new DummyPlannerTurnContext<int>(AgentCallKind.PlannerProposal, () => Task.FromResult(1));
        await InterruptAsync<int>((next, token) => middleware.InvokeAsync(context,
            (ctx, _) => next(ctx.Distribution, 1), token), cancel);

        Assert.False(session.Gate.Distribution.Prepare(1, "candidate"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerKeepsLastSavedGoalOnFailureOrCancellation(bool cancel)
    {
        var session = new DummyWorkerSession(GoalFramework.Create("調査", "", new()));
        var previous = new ShortTermGoal { Id = "previous" };
        session.SaveContext(previous);
        var middleware = new DummyWorkerSessionMiddleware(session, new(), null);
        var context = new DummyWorkerTurnContext(new ShortTermGoal { Id = "candidate" }, null);
        await InterruptAsync<ExecutionResult>((next, token) => middleware.InvokeAsync(context,
            (ctx, _) => next(ctx.Distribution, new(true, "完了", [], TokenUsage.Zero)), token), cancel);

        Assert.Equal(AgentCallKind.WorkerExecuteSameGoal, session.LoadContext(previous).Kind);
        Assert.False(session.Gate.Distribution.Prepare(1, "candidate"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatDiscardsUncommittedDistributionOnFailureOrCancellation(bool cancel)
    {
        var sessions = new ConversationSessions();
        var middleware = new ChatSessionMiddleware(sessions);
        var context = new DummyFrontChatContext(new(), " 状況 ", CyclePhase.Assessing,
            EngineRunState.Waiting, null, ConversationContext.Screen());
        await InterruptAsync<FrontDeskReply>((next, token) => middleware.InvokeAsync(context,
            (ctx, _) => next(ctx.Distribution, new("返答", TokenUsage.Zero)), token), cancel);

        var unchanged = await sessions.RunTurnAsync(context.Conversation.ConversationKey,
            state => Task.FromResult(state.Prepare(1, "candidate")), TestContext.Current.CancellationToken);
        Assert.False(unchanged);
    }

    // 終端で候補を準備した後、保存の直前に例外またはキャンセルを発生させる。
    private static async Task InterruptAsync<T>(
        Func<Func<KnowledgeDistributionState, T, Task<T>>, CancellationToken, Task<T>> run, bool cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<T> Finish(KnowledgeDistributionState state, T result)
        {
            state.Prepare(1, "candidate");
            if (!cancel)
            {
                throw new IOException("ターン失敗");
            }
            stop.Cancel();
            return Task.FromResult(result);
        }

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run(Finish, stop.Token));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => run(Finish, stop.Token));
        }
    }
}
