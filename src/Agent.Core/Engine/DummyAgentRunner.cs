using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 骨格用のダミー実装。MAF／Azure 接続前の配線確認に使う。
/// 決定的な再現ルール:
/// - 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
/// - 最初のサイクルの短期ゴールは「検証フィードバックループ」の再現用に、初回の検証で
///   証跡不足を指摘して不合格になり、指摘を受けて再実行すると合格する。
/// - ロードマップは固定の3ステップを返し、評価は「そのサイクルの短期ゴールが紐づく
///   ステップを、検証合格なら完了にする」規則で進める。そのため素直に回すと
///   4サイクル目（3サイクル目の確認待ちへ承認で応答した後）に長期ゴール達成まで届く。
/// </summary>
public sealed class DummyAgentRunner : IAgentRunner
{
    private int _proposeCallCount;
    private string? _feedbackDemoGoalTitle;
    private bool _feedbackDemoArmed;
    private readonly Dictionary<string, int> _executionCounts = new();

    /// <summary>Execute 中にダミーステップが記録されるたびに発火する（ライブ更新用）。</summary>
    public event Action<AttemptStep>? StepRecorded;

    /// <summary>ダミーは API を呼ばないため発火しない。</summary>
    public event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    private void RaiseStepRecorded(AttemptStep step)
    {
        try
        {
            StepRecorded?.Invoke(step);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    public Task<RoadmapCreationResult> CreateRoadmapAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        var goal = state.CurrentGoal;
        var roadmap = new Roadmap
        {
            GoalId = goal?.Id ?? string.Empty,
            GoalVersion = goal?.Version ?? 1,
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
                        "要約レポートが作成されている",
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
            "要約レポートが成果物として保存されている",
        };
        return Task.FromResult(new RoadmapCreationResult(roadmap, goalCriteria, TokenUsage.Zero));
    }

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        AgentState state, CycleReport report, CancellationToken cancellationToken)
    {
        var roadmap = state.Roadmap;
        if (roadmap is null)
        {
            return Task.FromResult(new RoadmapEvaluationResult(
                Array.Empty<RoadmapStepEvaluation>(), false,
                "（ダミー評価）ロードマップが無いため評価しません。", TokenUsage.Zero));
        }
        // 決定的規則: このサイクルの短期ゴールが紐づくステップは、検証合格なら完了、
        // 不合格なら進行中のままにする。他のステップは据え置き。
        var evaluations = new List<RoadmapStepEvaluation>();
        var linkedGoal = report.ShortTermGoalId is not null
            ? state.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
            : null;
        if (linkedGoal?.RoadmapStepId is { } stepId
            && roadmap.Steps.FirstOrDefault(s => s.Id == stepId) is { } step)
        {
            evaluations.Add(report.VerificationPassed
                ? new RoadmapStepEvaluation(step.Id, RoadmapStepStatus.Completed,
                    "（ダミー評価）紐づく短期ゴールが検証合格のため完了と判定。")
                : new RoadmapStepEvaluation(step.Id, RoadmapStepStatus.InProgress,
                    "（ダミー評価）紐づく短期ゴールが検証不合格のため完了にしない。"));
        }
        // 達成判定は、今回の評価を反映した後の状態で見る（エンジン側でも全ステップ完了を要求する）
        var completedAfter = roadmap.Steps.Count(s =>
            s.Status == RoadmapStepStatus.Completed
            || evaluations.Any(e => e.StepId == s.Id && e.Status == RoadmapStepStatus.Completed));
        var achieved = report.VerificationPassed
                       && roadmap.Steps.Count > 0
                       && completedAfter == roadmap.Steps.Count;
        var notes = $"（ダミー評価）ステップ {completedAfter}/{roadmap.Steps.Count} 完了" +
                    (achieved ? "。全ステップ完了のため長期ゴールの達成と判定。" : "。");
        return Task.FromResult(new RoadmapEvaluationResult(
            evaluations, achieved, notes, TokenUsage.Zero));
    }

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        _proposeCallCount++;
        var goalTitle = state.CurrentGoal?.Title ?? "（長期ゴール未設定）";
        // ロードマップがある場合は、候補をステップへ位置順に紐づける
        // （エンジン側で完了済みステップへのリンクは現在のステップへ倒される）。
        var steps = state.Roadmap?.Steps.OrderBy(s => s.Order).ToList();
        string? StepIdAt(int index) => steps is not null && index < steps.Count ? steps[index].Id : null;
        IReadOnlyList<ShortTermGoalProposal> proposals = new[]
        {
            new ShortTermGoalProposal(
                Title: $"現状棚卸し: {goalTitle}",
                Rationale: "長期ゴールの現在地を把握し、次の作業の前提を固める",
                ExpectedArtifact: "現状メモ（Markdown）",
                Criteria: new[] { "棚卸しメモが作成されている", "未解決事項が列挙されている" },
                BudgetSteps: 10,
                RoadmapStepId: StepIdAt(0)),
            new ShortTermGoalProposal(
                Title: "対象フォルダの文書抽出と要約レポート作成",
                Rationale: "最初のスキル doc-summary の実地確認",
                ExpectedArtifact: "要約レポート（Markdown）",
                Criteria: new[] { "棚卸し件数 = 要約件数 + スキップ件数" },
                BudgetSteps: 20,
                SkillName: "doc-summary",
                RoadmapStepId: StepIdAt(1)),
        };
        if (_proposeCallCount == 1)
        {
            // 検証フィードバックループの再現対象は、最初のサイクルで選ばれる短期ゴール。
            // 同じタイトルのゴールが次サイクル以降も提案されるため、再現は初回の一度きりにする。
            _feedbackDemoGoalTitle = proposals[0].Title;
            _feedbackDemoArmed = true;
        }
        // ダミーは API を呼ばないためトークン消費は 0
        // 決定的ルール: 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
        // それ以外のサイクルは通常報告として止まらず流れる。
        var nextCycle = state.CycleCount + 1;
        if (nextCycle % 3 == 0 && state.CurrentGoal is not null)
        {
            var currentTitle = state.CurrentGoal.Title;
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
    }

    public Task<TokenUsage> ReportCycleResultAsync(
        AgentState state, CycleReport report, CancellationToken cancellationToken)
    {
        // ダミーは継続文脈を持たないため、報告の投入は行わない（決定的な再現を保つ）
        return Task.FromResult(TokenUsage.Zero);
    }

    public Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? verificationFeedback, CancellationToken cancellationToken)
    {
        _executionCounts[goal.Id] = _executionCounts.GetValueOrDefault(goal.Id) + 1;
        if (verificationFeedback is not null)
        {
            // 指摘を受けての再実行: 証跡を補って改善した体にする
            var improved = new ExecutionResult(
                Succeeded: true,
                Summary: $"（ダミー実行・改善版）検証の指摘を踏まえて『{goal.Title}』を改善し、証跡を補って再実行しました。",
                Evidence: new[] { "dummy://no-artifact", "dummy://inventory-memo", "dummy://open-issues-list" },
                Usage: TokenUsage.Zero,
                Steps: DummySteps(
                    ("file_read", "path=inventory-memo.md", "（ダミー）既存の棚卸しメモを読みました"),
                    ("file_write", "path=inventory-memo.md, content（128 文字）: （ダミー）不足していた証拠を追記",
                        "書き込みました: inventory-memo.md（128 文字）")));
            foreach (var step in improved.Steps!)
            {
                RaiseStepRecorded(step);
            }
            return Task.FromResult(improved);
        }
        var result = new ExecutionResult(
            Succeeded: true,
            Summary: $"（ダミー実行）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
            Evidence: new[] { "dummy://no-artifact" },
            Usage: TokenUsage.Zero,
            Steps: DummySteps(
                ("file_list", "dir=., pattern=*", "3 件: a.xlsx / b.pdf / c.docx"),
                ("file_write", "path=inventory-memo.md, content（96 文字）: （ダミー）棚卸しメモ",
                    "書き込みました: inventory-memo.md（96 文字）")));
        foreach (var step in result.Steps!)
        {
            RaiseStepRecorded(step);
        }
        // ダミーは API を呼ばない（使用量 0）。ライブ更新の配線確認のため完了通知だけ出す
        try
        {
            ApiCallCompleted?.Invoke(TokenUsage.Zero);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
        return Task.FromResult(result);
    }

    /// <summary>ツリー表示を Azure 無しで試せるよう、決まったダミーステップを組み立てる。</summary>
    private static IReadOnlyList<AttemptStep> DummySteps(
        params (string Tool, string Args, string Result)[] items)
    {
        var startedAt = DateTimeOffset.Now;
        return items.Select((item, index) => new AttemptStep
        {
            Sequence = index + 1,
            ToolName = item.Tool,
            ArgumentsSummary = item.Args,
            ResultSummary = item.Result,
            Succeeded = true,
            StartedAt = startedAt.AddSeconds(index),
            DurationMilliseconds = 12 + index * 7,
        }).ToList();
    }

    public Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken)
    {
        // 検証フィードバックループの決定的再現: 再現対象ゴールは初回実行の証拠だけでは
        // 「棚卸しメモが作成されている」を確認できないとして落とし、再実行後は合格にする。
        if (_feedbackDemoArmed
            && goal.Title == _feedbackDemoGoalTitle
            && _executionCounts.GetValueOrDefault(goal.Id) <= 1)
        {
            _feedbackDemoArmed = false;
            return Task.FromResult(new VerificationResult(
                Passed: false,
                Notes: "（ダミー検証）基準「棚卸しメモが作成されている」について、証拠が成果物参照のみで" +
                       "メモ自体を確認できないため不合格。メモのパスと内容の抜粋を証拠に加えてください。",
                Usage: TokenUsage.Zero));
        }
        var passed = result.Succeeded && goal.Criteria.Count > 0;
        var notes = passed
            ? "（ダミー検証）証拠が提示され、検証基準が固定されていたため合格扱い。"
            : "（ダミー検証）証拠不足または検証基準未設定のため不合格。";
        return Task.FromResult(new VerificationResult(passed, notes, TokenUsage.Zero));
    }

    public Task<EscalationSummaryResult> SummarizeEscalationAsync(
        ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts, CancellationToken cancellationToken)
    {
        var result = new EscalationSummaryResult(
            RemainingIssues:
                $"（ダミー）{attempts.Count} 回の試行でも、検証基準の一部が証拠から確認できていません。",
            Recommendation:
                "（ダミー推奨案）不足している証拠を成果物へ追加する方針で承認し、次サイクルで補完させることを推奨します。",
            Usage: TokenUsage.Zero);
        return Task.FromResult(result);
    }
}
