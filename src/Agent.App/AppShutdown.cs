using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;

namespace Agent.App;

internal static class AppShutdown
{
    public static void Begin(GoalCycleEngine engine, ToolApprovalService approvals)
    {
        // 承認待ちが解除される前に、ループへ正常終了のキャンセルを伝える。
        engine.RequestShutdown();
        approvals.Stop();
    }
}
