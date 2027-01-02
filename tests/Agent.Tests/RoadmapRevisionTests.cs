using System.Text.Json;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Worker;
using static Agent.Core.Engine.Runners.Planner.RoadmapRevisionKind;

namespace Agent.Tests;

public class RoadmapRevisionTests
{
    private static Roadmap CreateRoadmap(RoadmapStepStatus status = RoadmapStepStatus.NotStarted) => new()
    {
        Steps =
        [
            new() { Id = "a", Title = "A", Order = 1, Status = status, CompletionCriteria = ["元の条件"] },
            new() { Id = "b", Title = "B", Order = 2, EvaluationNote = "根拠", EvaluatedAt = DateTimeOffset.UnixEpoch },
        ],
    };

    private static readonly RoadmapStepRevision Split = new(SplitStep, "a",
        NewSteps: [new("A1", ["条件1"]), new("A2", ["条件2"])]);
    private static readonly RoadmapStepRevision Add = new(AddStep, NewSteps: [new("C", ["条件"])]);
    private static readonly RoadmapStepRevision Swap = new(ReorderSteps, StepOrder: ["b", "a"]);
    private static readonly RoadmapStepRevision Refine = new(RefineCriteria, "a", ["新条件"]);

    private static void AssertRejected(Roadmap roadmap, params RoadmapStepRevision[] changes)
    {
        var before = JsonSerializer.Serialize(roadmap);
        var plan = RoadmapRevisionService.CreatePlan(roadmap, new("理由", changes), out var reason);

        Assert.Null(plan);
        Assert.NotEmpty(reason);
        Assert.Equal(before, JsonSerializer.Serialize(roadmap));
    }

    [Fact]
    public void LaterChangesMustResolveAgainstTheUpdatedSteps()
    {
        var roadmap = CreateRoadmap();
        AssertRejected(roadmap, Add, Swap);
        AssertRejected(roadmap, Split, Refine);
        AssertRejected(roadmap, Split, Split);
        AssertRejected(roadmap, Split, Add with { StepId = "a" });
        AssertRejected(roadmap, Refine, Swap, Split with { StepId = "missing" });
        AssertRejected(roadmap, Swap with { StepOrder = ["a", "a"] });
        AssertRejected(roadmap, Swap with { StepOrder = ["a", "missing"] });
        AssertRejected(roadmap, Add, new RoadmapStepRevision(ChangeGoalCriteria));
    }

    [Fact]
    public void CompletedStepsAreProtectedAndActiveCriteriaCannotChange()
    {
        var roadmap = CreateRoadmap(RoadmapStepStatus.Completed);
        AssertRejected(roadmap, Refine);
        AssertRejected(roadmap, Split);
        AssertRejected(roadmap, Swap);
        AssertRejected(CreateRoadmap(RoadmapStepStatus.InProgress), Add, Refine);
    }

    [Fact]
    public void RepeatedRefinementUsesLastCriteriaOnCopyOnly()
    {
        var roadmap = CreateRoadmap();
        var plan = RoadmapRevisionService.CreatePlan(roadmap,
            new("理由", [Refine, Refine with { CompletionCriteria = [" 最終 ", ""] }]), out _);

        Assert.NotNull(plan);
        Assert.Equal(["最終"], plan.Steps[0].CompletionCriteria);
        Assert.Equal(["元の条件"], roadmap.Steps[0].CompletionCriteria);
    }

    [Fact]
    public void ReorderThenSplitAndInsertPreservesProgressAndEvaluation()
    {
        var roadmap = CreateRoadmap(RoadmapStepStatus.InProgress);
        var plan = RoadmapRevisionService.CreatePlan(roadmap,
            new("理由", [Swap, Split, Add with { StepId = "b" }]), out _);

        Assert.NotNull(plan);
        Assert.Equal(["B", "C", "A1", "A2"], plan.Steps.Select(s => s.Title));
        Assert.Equal([1, 2, 3, 4], plan.Steps.Select(s => s.Order));
        Assert.Equal(RoadmapStepStatus.InProgress, plan.Steps[2].Status);
        Assert.Equal(RoadmapStepStatus.NotStarted, plan.Steps[3].Status);
        Assert.Equal("根拠", plan.Steps[0].EvaluationNote);
        Assert.Equal(DateTimeOffset.UnixEpoch, plan.Steps[0].EvaluatedAt);
        Assert.Contains("ステップ2『A』", plan.Summary);
        Assert.Equal(["a", "b"], roadmap.Steps.Select(s => s.Id));
    }

    [Theory]
    [InlineData(true, "順序変更のステップ並び")]
    [InlineData(false, "完了条件の具体化の対象ステップ")]
    public async Task InvalidRevisionFinishesCycleAwaitingConfirmation(bool addFirst, string reason)
    {
        using var agent = new TestAgent();
        var (engine, framework) = Setup(agent, addFirst ? [Add, Swap] : [Split, Refine]);
        var roadmap = framework.Roadmap!;
        var original = roadmap.Steps.ToArray();

        var report = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.True(engine.IsAwaitingSupervisorResponse);
        Assert.Contains(reason, report.LongTermGoalChangeProposal);
        Assert.Equal(1, framework.CycleCount);
        // 通常のサイクル評価で状態・評価時刻は更新されるが、改訂は反映されない。
        Assert.Same(roadmap, framework.Roadmap);
        Assert.Equal(original, roadmap.Steps);
        Assert.Equal([1, 2], roadmap.Steps.Select(s => s.Order));
        Assert.Equal(["元の条件"], roadmap.Steps[0].CompletionCriteria);
        Assert.Equal(1, roadmap.Version);
        Assert.Empty(roadmap.Revisions);
        Assert.DoesNotContain(framework.Lessons, l => l.StartsWith("[ロードマップ改訂 サイクル"));
    }

    [Fact]
    public async Task ValidRevisionCommitsOneVersionRecordAndLesson()
    {
        using var agent = new TestAgent();
        var (engine, framework) = Setup(agent, [Swap, Refine, Add]);

        var report = await engine.RunOneCycleAsync(TestContext.Current.CancellationToken);

        Assert.False(engine.IsAwaitingSupervisorResponse);
        var roadmap = framework.Roadmap!;
        Assert.Equal(["B", "A", "C"], roadmap.Steps.Select(s => s.Title));
        Assert.Equal(["新条件"], roadmap.Steps[1].CompletionCriteria);
        Assert.Equal(2, roadmap.Version);
        var record = Assert.Single(roadmap.Revisions);
        Assert.Equal(roadmap.Version, record.RoadmapVersion);
        Assert.Equal("理由", record.Reason);
        Assert.Equal("未着手ステップの順序を変更／ステップ2『A』の完了条件を具体化／ステップを追加（C）", record.Summary);
        Assert.Contains(record.Summary, report.RoadmapNote);
        Assert.Contains(record.Summary, Assert.Single(framework.Lessons, l => l.StartsWith("[ロードマップ改訂 サイクル")));
    }

    private static (GoalCycleEngine, GoalFramework) Setup(TestAgent agent, RoadmapStepRevision[] changes)
    {
        var framework = agent.Engine.AddFramework("調査", null, null);
        framework.Roadmap = CreateRoadmap();
        framework.Roadmap.GoalId = framework.Goal.Id;
        framework.Roadmap.GoalVersion = framework.Goal.Version;
        var runners = new RevisionRunners(agent.Runners.FrameworkRunners, framework, new("理由", changes));
        return (new GoalCycleEngine(runners, agent.Runners.Verifier, agent.Runners.Curator, agent.Events,
            agent.Engine.State, frameworksRoot: agent.Engine.FrameworksRoot), framework);
    }

    // Dummy の短期ゴール提案にだけ改訂案を添える。
    private sealed class RevisionRunners(IFrameworkRunnerRegistry inner, GoalFramework framework,
        RoadmapRevisionProposal revision) : IFrameworkRunnerRegistry, IPlannerRunner
    {
        private readonly IPlannerRunner planner = inner.PlannerFor(framework);
        public string FrameworkId => planner.FrameworkId;
        public IPlannerRunner PlannerFor(GoalFramework target) => this;
        public IWorkerRunner WorkerFor(GoalFramework target) => inner.WorkerFor(target);
        public Task DiscardFrameworkAsync(GoalFramework target, CancellationToken token) =>
            inner.DiscardFrameworkAsync(target, token);
        public async Task<ProposalsResult> ProposeShortTermGoalsAsync(CancellationToken token) =>
            (await planner.ProposeShortTermGoalsAsync(token)) with { RoadmapRevision = revision };
        public Task<RoadmapCreationResult> CreateRoadmapAsync(CancellationToken token) =>
            planner.CreateRoadmapAsync(token);
        public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(CycleReport report, CancellationToken token) =>
            planner.EvaluateRoadmapAsync(report, token);
        public Task<TokenUsage> ReportCycleResultAsync(CycleReport report, CancellationToken token) =>
            planner.ReportCycleResultAsync(report, token);
        public Task<TokenUsage> ReportSupervisorInstructionAsync(SupervisorInstruction instruction, CancellationToken token) =>
            planner.ReportSupervisorInstructionAsync(instruction, token);
    }
}
