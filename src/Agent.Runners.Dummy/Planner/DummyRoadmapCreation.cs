using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

internal sealed class DummyRoadmapCreation(
    GoalFramework framework, TurnDelegate<DummyPlannerTurnContext<RoadmapCreationResult>, RoadmapCreationResult> pipeline)
{
    private readonly GoalFramework _framework = framework;

    internal Task<RoadmapCreationResult> RunAsync(CancellationToken cancellationToken) =>
        pipeline(new(AgentCallKind.PlannerRoadmap, () =>
        {
            var goal = _framework.Goal;
            // 成果物ファイルが不要な目的では、完了条件にファイル作成を必須にしない（Issue #48）
            var artifactNeeded = _framework.Purpose.ArtifactFileNeeded;
            var roadmap = new Roadmap
            {
                GoalId = goal.Id,
                GoalVersion = goal.Version,
                Version = 1,
                Steps = new List<RoadmapStep>
                {
                    new()
                    {
                        Order = 1,
                        Title = "対象の棚卸しと現状把握",
                        CompletionCriteria = new List<string>
                        {
                            "棚卸しメモが作成されている",
                            "未解決事項が列挙されている",
                        },
                    },
                    new()
                    {
                        Order = 2,
                        Title = "文書抽出と要約レポートの作成",
                        CompletionCriteria = new List<string>
                        {
                            "棚卸し件数 = 要約件数 + スキップ件数",
                            artifactNeeded ? "要約レポートが作成されている" : "要約結果が報告に含まれている",
                        },
                    },
                    new()
                    {
                        Order = 3,
                        Title = "レポートの確認と仕上げ",
                        CompletionCriteria = new List<string>
                        {
                            "レポートの内容が確認されている",
                            "残課題が記録されている",
                        },
                    },
                },
            };
            IReadOnlyList<string> goalCriteria = new[]
            {
                "全ステップが完了している",
                artifactNeeded ? "要約レポートが成果物として保存されている" : "結果が報告に含まれている",
            };
            return Task.FromResult(new RoadmapCreationResult(roadmap, goalCriteria, TokenUsage.Zero));
        }), cancellationToken);
}
