using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Planner;

internal sealed class DummyGoalProposals(
    GoalFramework framework, TurnDelegate<DummyPlannerTurnContext<ProposalsResult>, ProposalsResult> pipeline)
{
    private readonly GoalFramework _framework = framework;

    internal Task<ProposalsResult> RunAsync(CancellationToken cancellationToken) =>
        pipeline(new(AgentCallKind.PlannerProposal, () =>
        {
            var goalTitle = _framework.Goal.Title;
            // ロードマップがある場合は、候補をステップへ位置順に紐づける
            // （エンジン側で完了済みステップへのリンクは現在のステップへ倒される）。
            var steps = _framework.Roadmap?.Steps.OrderBy(s => s.Order).ToList();
            string? StepIdAt(int index) => steps is not null && index < steps.Count ? steps[index].Id : null;
            IReadOnlyList<ShortTermGoalProposal> proposals = new[]
            {
                new ShortTermGoalProposal(
                    Title: $"現状棚卸し: {goalTitle}",
                    Rationale: "長期ゴールの現在地を把握し、次の作業の前提を固める",
                    ExpectedArtifact: _framework.Purpose.ArtifactFileNeeded
                        ? "現状メモ（Markdown）" : "現状の要点（報告に含める）",
                    BudgetSteps: 10,
                    RoadmapStepId: StepIdAt(0),
                    ToolIds: []),
                new ShortTermGoalProposal(
                    Title: "対象フォルダの文書抽出と要約レポート作成",
                    Rationale: "最初のスキル doc-summary の実地確認",
                    ExpectedArtifact: _framework.Purpose.ArtifactFileNeeded
                        ? "要約レポート（Markdown）" : "要約結果（報告に含める）",
                    BudgetSteps: 20,
                    SkillName: "doc-summary",
                    RoadmapStepId: StepIdAt(1),
                    ToolIds: []),
            };
            // ダミーは API を呼ばないためトークン消費は 0
            // 決定的ルール: 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
            // それ以外のサイクルは通常報告として止まらず流れる。
            var nextCycle = _framework.CycleCount + 1;
            // 停滞マーカー（Issue #37）では変更提案の確認待ちを挟まず、停滞検知まで回し続ける
            if (nextCycle % 3 == 0 && !goalTitle.Contains("（停滞）"))
            {
                var currentTitle = _framework.Goal.Title;
                return Task.FromResult(new ProposalsResult(
                    proposals,
                    TokenUsage.Zero,
                    LongTermGoalChangeProposal:
                        $"（ダミー提案）サイクル {nextCycle} の現状把握で、対象に月次サマリーの作成を加えると" +
                        "長期ゴールの価値が上がると判断しました。長期ゴールの対象範囲の拡張を提案します。",
                    ProposedGoalTitle: $"{currentTitle}＋月次サマリーの作成",
                    ProposedGoalDescription: "（ダミー提案による新版の説明）対象範囲に月次サマリーの作成を追加する。"));
            }
            return Task.FromResult(new ProposalsResult(proposals, TokenUsage.Zero));
        }), cancellationToken);
}
