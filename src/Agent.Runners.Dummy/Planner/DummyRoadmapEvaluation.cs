using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

internal sealed class DummyRoadmapEvaluation(
    GoalFramework framework, TurnDelegate<DummyPlannerTurnContext<RoadmapEvaluationResult>, RoadmapEvaluationResult> pipeline)
{
    private readonly GoalFramework _framework = framework;

    internal Task<RoadmapEvaluationResult> RunAsync(CycleReport report, CancellationToken cancellationToken) =>
        pipeline(new(AgentCallKind.PlannerRoadmapEvaluation, () =>
        {
            var roadmap = _framework.Roadmap;
            if (roadmap is null)
            {
                return Task.FromResult(new RoadmapEvaluationResult(
                    Array.Empty<RoadmapStepEvaluation>(), false,
                    "（ダミー評価）ロードマップが無いため評価しません。", TokenUsage.Zero));
            }
            // 決定的規則: このサイクルの短期ゴールが紐づくステップは、方向確認が軌道上なら
            // 完了、軽微な逸脱なら進行中のまま（次の短期ゴールで軌道修正）にする。
            // 他のステップは据え置き。
            var evaluations = new List<RoadmapStepEvaluation>();
            var linkedGoal = report.ShortTermGoalId is not null
                ? _framework.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
                : null;
            var onTrack = report.DirectionCheck?.OnTrack ?? report.Outcome == ShortTermGoalStatus.Completed;
            // 停滞マーカー（Issue #37）: ステップを完了にせず、進捗が止まった状態を再現する
            var stagnant = _framework.Goal.Title.Contains("（停滞）");
            if (linkedGoal?.RoadmapStepId is { } stepId
                && roadmap.Steps.FirstOrDefault(s => s.Id == stepId) is { } step)
            {
                evaluations.Add(onTrack && !stagnant
                    ? new RoadmapStepEvaluation(step.Id, RoadmapStepStatus.Completed,
                        "（ダミー評価）紐づく短期ゴールが方向確認で軌道上のため完了と判定。")
                    : new RoadmapStepEvaluation(step.Id, RoadmapStepStatus.InProgress,
                        stagnant
                            ? "（ダミー評価）停滞マーカーのため、ステップを完了にせず進行中のままにする。"
                            : "（ダミー評価）方向確認で逸脱が検知されたため、完了にせず軌道修正を待つ。"));
            }
            // 達成判定は、今回の評価を反映した後の状態で見る（エンジン側でも全ステップ完了を要求する）
            var completedAfter = roadmap.Steps.Count(s =>
                s.Status == RoadmapStepStatus.Completed
                || evaluations.Any(e => e.StepId == s.Id && e.Status == RoadmapStepStatus.Completed));
            var achieved = onTrack && !stagnant
                           && roadmap.Steps.Count > 0
                           && completedAfter == roadmap.Steps.Count;
            var notes = $"（ダミー評価）ステップ {completedAfter}/{roadmap.Steps.Count} 完了" +
                        (achieved ? "。全ステップ完了のため長期ゴールの達成と判定。" : "。");
            // 窓口への申し送り（Issue #36）も決定的に生成する。ゴールと目的に照らした
            // 依頼者向け報告として、完了内容・成果物の所在・次にやることを並べる。
            var evidence = report.VerificationEvidence
                .Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
            var handoverLines = new List<string>
            {
                $"（ダミー申し送り）長期ゴール『{_framework.Goal.Title}』について、" +
                $"短期ゴール『{report.ShortTermGoalTitle}』の結果を報告します。",
                $"分かったこと・できたこと: {report.CompletedSummary}",
            };
            if (evidence.Count > 0)
            {
                handoverLines.Add("証拠: " + string.Join("／", evidence));
            }
            handoverLines.Add(achieved
                ? "次にやること: 長期ゴールを達成しました。追加の依頼があれば窓口へどうぞ。"
                : $"次にやること: ロードマップはステップ {completedAfter}/{roadmap.Steps.Count} 完了で、残りのステップを進めます。");
            return Task.FromResult(new RoadmapEvaluationResult(
                evaluations, achieved, notes, TokenUsage.Zero,
                FrontDeskHandover: string.Join("\n", handoverLines)));
        }), cancellationToken);
}
