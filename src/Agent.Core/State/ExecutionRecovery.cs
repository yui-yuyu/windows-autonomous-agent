using Agent.Core.Models;

namespace Agent.Core.State;

internal static class ExecutionRecovery
{
    internal static bool NeedsRecovery(GoalFramework framework) =>
        framework.Execution?.Status == ExecutionStatus.Interrupted ||
        framework.ShortTermGoals.Any(g => g.Status == ShortTermGoalStatus.Interrupted);

    internal static bool CanResume(AgentState state, GoalFramework framework)
    {
        if (framework.Execution is not { Stage: ExecutionStage.Planned,
            Status: ExecutionStatus.Interrupted, OutcomeUnknown: false } run)
            return false;

        return state.ActiveFramework == framework && state.Frameworks.Count(f => f.Id == framework.Id) == 1
            && framework.Status == GoalFrameworkStatus.Active && framework.Goal.Status == LongTermGoalStatus.Active
            && framework.Id == run.FrameworkId && framework.Goal.Id == framework.Id
            && framework.Goal.Version == run.GoalVersion && framework.CycleCount + 1 == run.CycleNumber
            && framework.CurrentScheduleRunNumber == run.ScheduleRunNumber
            && (framework.ScheduleId is null || run.ScheduleRunNumber is not null)
            && framework.PendingRetryGoalId is null && framework.PendingAttentionCycleNumber is null
            && run.RunId != Guid.Empty && run.AttemptId != Guid.Empty && !string.IsNullOrWhiteSpace(run.GoalId)
            && framework.ShortTermGoals.Count(g => g.Id == run.GoalId) == 1
            && framework.ShortTermGoals.Count(g => g.Status == ShortTermGoalStatus.Interrupted) == 1
            && framework.ShortTermGoals.Any(g => g.Id == run.GoalId && g.Status == ShortTermGoalStatus.Interrupted);
    }

    internal static string? Repair(AgentState state, out bool changed)
    {
        changed = false;
        var notices = new List<string>();
        foreach (var framework in state.Frameworks)
        {
            var run = framework.Execution;
            var running = framework.ShortTermGoals.Where(g => g.Status == ShortTermGoalStatus.Running).ToList();
            if (running.Count == 0 && run?.Status != ExecutionStatus.Running && !NeedsRecovery(framework))
                continue;

            foreach (var goal in running)
                goal.Status = ShortTermGoalStatus.Interrupted;

            if (run?.Status == ExecutionStatus.Running)
            {
                foreach (var goal in framework.ShortTermGoals.Where(g => g.Id == run.GoalId))
                    goal.Status = ShortTermGoalStatus.Interrupted;
                framework.Execution = run with { Status = ExecutionStatus.Interrupted,
                    OutcomeUnknown = run.OutcomeUnknown || running.Count != 1 || running[0].Id != run.GoalId };
            }
            if ((running.Count > 0 && run?.Status != ExecutionStatus.Running) || !CanResume(state, framework))
            {
                // 旧形式や不整合も、後で枠組みを切り替えただけでは再開させない。
                framework.Execution = (framework.Execution is { Status: ExecutionStatus.Interrupted } interrupted
                    ? interrupted
                    : new ExecutionCheckpoint(framework.Id, framework.Goal.Version,
                        running.FirstOrDefault()?.Id ?? "", framework.CycleCount + 1,
                        Guid.Empty, Guid.Empty, framework.CurrentScheduleRunNumber,
                        ExecutionStage.Executing, ExecutionStatus.Interrupted)) with { OutcomeUnknown = true };
                notices.Add($"『{framework.Goal.Title}』は中断されました。操作結果が不明のため上司確認待ちです。");
            }
            else
                notices.Add($"『{framework.Goal.Title}』は実行前に中断されました。同じ短期ゴールから再開します。");
            changed |= running.Count > 0 || run != framework.Execution;
        }
        return notices.Count == 0 ? null : string.Join(Environment.NewLine, notices);
    }
}
