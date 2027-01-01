using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Planner.Dummy;

/// <summary>
/// プランナーのダミーセッション管理（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyPlannerRunner と組で
/// 生成・保持される。履歴の代わりに枠組みごとの配布状態だけを持つ。
/// </summary>
internal sealed class DummyPlannerSession
{
    private readonly SessionGate _gate = new();
    internal string FrameworkId { get; }

    internal DummyPlannerSession(GoalFramework framework) =>
        FrameworkId = framework.Id;

    internal Task<T> RunTurnAsync<T>(
        Func<KnowledgeDistributionState, Task<T>> execute, CancellationToken cancellationToken) =>
        _gate.RunAsync(async () =>
        {
            var result = await execute(_gate.Distribution);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);
}
