using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// プランナーのダミーセッション管理（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyPlannerRunner と組で
/// 生成・保持される。ダミープランナーは継続文脈を持たないため、
/// ここは担当枠組みの保持だけを行う（報告・上司指示の投入は行わない）。
/// </summary>
internal sealed class DummyPlannerSession
{
    internal string FrameworkId { get; }

    internal DummyPlannerSession(GoalFramework framework) =>
        FrameworkId = framework.Id;
}
