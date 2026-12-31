using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// プランナーのダミーセッション管理（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyPlannerRunner と組で
/// 生成・保持される。履歴の代わりに枠組みごとの配布状態だけを持つ。
/// </summary>
internal sealed class DummyPlannerSession
{
    internal SessionGate Gate { get; } = new();
    internal string FrameworkId { get; }

    internal DummyPlannerSession(GoalFramework framework) =>
        FrameworkId = framework.Id;
}
