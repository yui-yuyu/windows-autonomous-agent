using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Runners.Dummy.Shared;

namespace Agent.Runners.Dummy.Planner;

/// <summary>
/// プランナーのダミー実装（決定的な再現ルールは DummyRunnerFactory 参照）。
/// 本物と同じく枠組みごとのインスタンスで、生成時に GoalFramework 実体が固定される。
/// セッション管理は所有者である組み立て側（レジストリ）が作った
/// DummyPlannerSession と組で保持される（ダミーは継続文脈を持たない）。
/// </summary>
internal sealed class DummyPlannerRunner : IPlannerRunner
{
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyCallMeasurement _measurement;
    private readonly GoalFramework _framework;
    private readonly DummyPlannerSession _session;

    public string FrameworkId => _session.FrameworkId;

    internal DummyPlannerRunner(
        KnowledgeDistributor distributor, DummyCallMeasurement measurement,
        GoalFramework framework, DummyPlannerSession session)
    {
        _distributor = distributor;
        _measurement = measurement;
        _framework = framework;
        _session = session;
    }

    public Task<RoadmapCreationResult> CreateRoadmapAsync(
        CancellationToken cancellationToken) =>
        _session.RunTurnAsync(distribution =>
        {
            _measurement.Measure(AgentCallKind.PlannerRoadmap, _framework,
                _distributor.KnowledgeSectionFor(KnowledgeRole.Planner,
                    distribution, _framework.Goal.Version).Length);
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
        }, cancellationToken);

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        _session.RunTurnAsync(distribution =>
        {
            _measurement.Measure(AgentCallKind.PlannerRoadmapEvaluation, _framework,
                _distributor.KnowledgeSectionFor(KnowledgeRole.Planner,
                    distribution, _framework.Goal.Version).Length);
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
        }, cancellationToken);

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        CancellationToken cancellationToken) =>
        _session.RunTurnAsync(distribution =>
        {
            _measurement.Measure(AgentCallKind.PlannerProposal, _framework,
                _distributor.KnowledgeSectionFor(KnowledgeRole.Planner,
                    distribution, _framework.Goal.Version).Length);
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
        }, cancellationToken);

    public Task<TokenUsage> ReportCycleResultAsync(
        CycleReport report, CancellationToken cancellationToken) =>
        _session.RunTurnAsync(_ =>
        {
            _measurement.Measure(AgentCallKind.PlannerCycleReport, _framework);
            // ダミーは継続文脈を持たないため、報告の投入は行わない（決定的な再現を保つ）
            return Task.FromResult(TokenUsage.Zero);
        }, cancellationToken);

    /// <summary>
    /// 実現可能性の判断のダミー実装（決定的。Issue #27、#30 で再定義）。
    /// 「（申告を退ける）」の申告だけなら却下し、それ以外は期待成果物を
    /// 実現可能な形へ修正する。「（往復上限）」は修正後もマーカーを残すため
    /// 申告が繰り返され、エンジンの往復上限で確認待ちになる。
    /// </summary>
    public Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        ShortTermGoal goal,
        IReadOnlyList<GoalInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken) =>
        _session.RunTurnAsync(distribution =>
        {
            _measurement.Measure(AgentCallKind.PlannerFeasibility, _framework,
                _distributor.KnowledgeSectionFor(KnowledgeRole.Planner,
                    distribution, _framework.Goal.Version).Length);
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
        }, cancellationToken);

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken) =>
        _session.RunTurnAsync(_ =>
        {
            _measurement.Measure(AgentCallKind.PlannerSupervisorInstruction, _framework,
                otherChars: instruction.Text.Length);
            // ダミーは継続文脈を持たないため、プランナーへの投入は行わない（状態には記録済み）
            return Task.FromResult(TokenUsage.Zero);
        }, cancellationToken);
}
