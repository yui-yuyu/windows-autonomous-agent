using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

/// <summary>
/// 実現可能性の判断のダミー実装（決定的。Issue #27、#30 で再定義）。
/// 「（申告を退ける）」の申告だけなら却下し、それ以外は期待成果物を
/// 実現可能な形へ修正する。「（往復上限）」は修正後もマーカーを残すため
/// 申告が繰り返され、エンジンの往復上限で確認待ちになる。
/// </summary>
internal sealed class DummyFeasibilityJudgment(
    GoalFramework framework, TurnDelegate<DummyPlannerTurnContext<GoalFeasibilityJudgment>, GoalFeasibilityJudgment> pipeline)
{
    private readonly GoalFramework _framework = framework;

    internal Task<GoalFeasibilityJudgment> RunAsync(ShortTermGoal goal, CancellationToken cancellationToken) =>
        pipeline(new(AgentCallKind.PlannerFeasibility, () =>
        {
            var markerText = goal.Title + "／" + goal.ExpectedArtifact;
            if (markerText.Contains("（申告を退ける）")
                && !markerText.Contains("（ツールで実現不可能）")
                && !markerText.Contains("（往復上限）"))
            {
                return Task.FromResult(new GoalFeasibilityJudgment(
                    GoalFeasibilityDecision.Rejected,
                    "（ダミー判断）ファイル基本ツールの工夫で実現できるため、申告を退けてそのまま実行させます。",
                    TokenUsage.Zero));
            }
            var revisedArtifact = markerText.Contains("（往復上限）")
                ? goal.ExpectedArtifact + "（再申告）"
                : _framework.Purpose.ArtifactFileNeeded
                    ? "成果物（Markdown）。ファイル基本ツールで作成・確認できる形にする"
                    : "結果の報告テキスト。ファイル基本ツールで確認できる形にする";
            return Task.FromResult(new GoalFeasibilityJudgment(
                GoalFeasibilityDecision.RevisedGoal,
                "（ダミー判断）申告されたゴールは与えられたツールでは実現できないため、" +
                "作業開始前の是正として実現可能な期待成果物へ修正します。",
                TokenUsage.Zero,
                RevisedExpectedArtifact: revisedArtifact));
        }), cancellationToken);
}
