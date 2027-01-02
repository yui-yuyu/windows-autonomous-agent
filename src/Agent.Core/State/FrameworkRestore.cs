using Agent.Core.Models;

namespace Agent.Core.State;

internal static class FrameworkRestore
{
    // 選択状態だけを修復する。中断した実行の判定・再試行や確認待ちの解除は行わない (#87)。
    internal static string? Repair(AgentState state)
    {
        var id = state.ActiveFrameworkId;
        var selected = !string.IsNullOrWhiteSpace(id) && state.Frameworks.Count(f => f.Id == id) == 1
            ? state.ActiveFramework : null;
        var valid = selected is { Status: GoalFrameworkStatus.Active, Goal.Status: LongTermGoalStatus.Active };
        var hasActive = state.Frameworks.Any(f => f.Status == GoalFrameworkStatus.Active
            || f.Goal.Status == LongTermGoalStatus.Active);

        // 達成直後は表示用のポインタが残る。未選択も通常の待機状態。
        if (!hasActive && (id is null || selected is
            { Status: GoalFrameworkStatus.Achieved, Goal.Status: LongTermGoalStatus.Achieved }))
            return null;

        var changed = false;
        foreach (var framework in state.Frameworks)
        {
            if (valid && framework == selected) continue;
            var goal = framework.Goal;
            if (framework.Status != GoalFrameworkStatus.Active && goal.Status != LongTermGoalStatus.Active)
                continue;

            if (framework.Status == GoalFrameworkStatus.Achieved || goal.Status == LongTermGoalStatus.Achieved)
            {
                framework.Status = GoalFrameworkStatus.Achieved;
                goal.Status = LongTermGoalStatus.Achieved;
            }
            else
            {
                if (framework.Status != GoalFrameworkStatus.Archived)
                    framework.Status = GoalFrameworkStatus.Suspended;
                goal.Status = LongTermGoalStatus.Suspended;
            }
            changed = true;
        }

        if (valid)
            return changed ? $"状態: 枠組み {id} を維持し、余分な Active を解除しました。" : null;

        state.ActiveFrameworkId = null;
        state.IsPaused = true;
        return $"状態: 作業対象を特定できないため一時停止しました（ActiveFrameworkId={id ?? "null"}）。枠組みを確認して選択し、再開してください。";
    }
}
