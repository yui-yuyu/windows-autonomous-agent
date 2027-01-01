using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

internal sealed class DummyPlannerRunner(
    string frameworkId,
    DummyRoadmapCreation creation,
    DummyRoadmapEvaluation evaluation,
    DummyGoalProposals proposals,
    DummyFeasibilityJudgment feasibility,
    DummyPlannerReports reports) : IPlannerRunner
{
    public string FrameworkId => frameworkId;

    public Task<RoadmapCreationResult> CreateRoadmapAsync(
        CancellationToken cancellationToken) =>
        creation.RunAsync(cancellationToken);

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        evaluation.RunAsync(report, cancellationToken);

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        CancellationToken cancellationToken) =>
        proposals.RunAsync(cancellationToken);

    public Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        ShortTermGoal goal,
        IReadOnlyList<GoalInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken) =>
        feasibility.RunAsync(goal, cancellationToken);

    public Task<TokenUsage> ReportCycleResultAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        reports.ReportCycleResultAsync(cancellationToken);

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken) =>
        reports.ReportSupervisorInstructionAsync(instruction, cancellationToken);
}
