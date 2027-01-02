using Agent.Core.Models;

namespace Agent.Tests;

public sealed class AgentStateUsageTests
{
    [Fact]
    public void ConcurrentAddsPreserveEveryIncrement()
    {
        var state = new AgentState();
        var delta = new TokenUsage(7, 2, 10, 3, 1);
        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 10_000; i++)
                state.AddUsage(delta);
        });

        Assert.Equal(new TokenUsage(560_000, 160_000, 800_000, 240_000, 80_000),
            state.GetUsageSnapshot());
    }

    [Fact]
    public void SnapshotsStayConsistentDuringUpdates()
    {
        var state = new AgentState();
        var delta = new TokenUsage(7, 1, 0, 3, 2);
        Parallel.For(0, 4, _ =>
        {
            for (var i = 0; i < 5_000; i++)
            {
                state.AddUsage(delta);
                var snapshot = state.GetUsageSnapshot();
                var n = snapshot.OutputTokens;
                Assert.Equal(new TokenUsage(7 * n, n, 8 * n, 3 * n, 2 * n), snapshot);
            }
        });
    }
}
