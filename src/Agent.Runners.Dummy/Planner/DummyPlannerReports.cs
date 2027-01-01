using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

internal sealed class DummyPlannerReports(
    TurnDelegate<DummyPlannerTurnContext<TokenUsage>, TokenUsage> reporting)
{
    // ダミーは継続文脈を持たないため、報告・指示は計測のみ行う。
    internal Task<TokenUsage> ReportCycleResultAsync(CancellationToken cancellationToken) =>
        reporting(new(AgentCallKind.PlannerCycleReport, NoUsage), cancellationToken);

    internal Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken) =>
        reporting(new(AgentCallKind.PlannerSupervisorInstruction, NoUsage, instruction), cancellationToken);

    private static Task<TokenUsage> NoUsage() => Task.FromResult(TokenUsage.Zero);
}
