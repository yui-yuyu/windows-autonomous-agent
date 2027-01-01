using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Models;

namespace Agent.Runners.Maf.Planner;

internal sealed class PlannerRunner(
    GoalFramework framework,
    RoadmapCreation creation,
    RoadmapEvaluation evaluation,
    GoalProposals proposals,
    FeasibilityJudgment feasibility,
    PlannerReports reports) : IPlannerRunner
{
    public string FrameworkId => framework.Id;

    public Task<RoadmapCreationResult> CreateRoadmapAsync(
        CancellationToken cancellationToken) =>
        creation.CreateRoadmapAsync(cancellationToken);

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        evaluation.EvaluateRoadmapAsync(report, cancellationToken);

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        CancellationToken cancellationToken) =>
        proposals.ProposeShortTermGoalsAsync(cancellationToken);

    public Task<TokenUsage> ReportCycleResultAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        reports.ReportCycleResultAsync(report, cancellationToken);

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken) =>
        reports.ReportSupervisorInstructionAsync(instruction, cancellationToken);

    public Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        ShortTermGoal goal,
        IReadOnlyList<GoalInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken) =>
        feasibility.JudgeGoalFeasibilityAsync(goal, declarations, cancellationToken);
}
