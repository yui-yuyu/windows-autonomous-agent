using Agent.Core.Knowledge;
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
/// - 検証基準の実現可能性（Issue #27）: 基準の文面にマーカーがある場合に決定的に再現する。
///   「（ツールで実現不可能）」を含む基準は実行冒頭に申告され、プランナー判断で
///   実現可能な基準へ修正されて合格まで進む。「（申告を退ける）」を含む基準は申告が
///   却下され、そのまま実行して合格する。「（往復上限）」を含む基準は修正後もマーカーが
///   残るため申告が繰り返され、往復上限で確認待ちになる。
/// - 共有ナレッジ（Issue #25）: KnowledgeStore が渡された場合、各役割の呼び出しで
///   配布タグに合う分類の配布イベントを発火する（検証者は環境系のみ。フェーズ記録と
///   画面の可視化の配線確認用）。窓口キーワード「ナレッジ追記: 分類 | 内容」で追記、
///   「ナレッジ一覧」で目次を返す。整理役は重複行の除去を決定的に行う。
///   ストアが渡されない場合はナレッジ関連の動作を一切しない。
/// - ワーカー文脈の維持（Issue #29）: 実際の文脈は持たないが、枠組み＋長期ゴールの
///   版に紐づく継続状態（新規／同一ゴール継続／前ゴールから引き継ぎ）を追跡し、
///   実行サマリーに明記する。版上げ・破棄（アーカイブ）・無効化（中止）で新規に戻る。
/// </summary>
public sealed class DummyAgentRunner : IAgentRunner
{
    private readonly HashSet<string> _proposedFrameworkIds = new();
    private readonly Dictionary<string, string> _feedbackDemoGoalTitles = new();
    private readonly HashSet<string> _feedbackDemoArmedFrameworkIds = new();
    private readonly Dictionary<string, int> _executionCounts = new();
    private readonly KnowledgeStore? _knowledge;
    private readonly Dictionary<KnowledgeRole, string> _knowledgeHashes = new();
    // ワーカー文脈の継続状態（Issue #29 の配線確認用）
    private string? _workerContextFrameworkId;
    private int _workerContextGoalVersion;
    private string? _workerContextGoalId;

    public DummyAgentRunner(KnowledgeStore? knowledgeStore = null)
    {
        _knowledge = knowledgeStore;
    }

    /// <summary>役割へ共有ナレッジが配布されたときに発火する（可視化用）。</summary>
    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;

    /// <summary>
    /// 共有ナレッジの配布を再現する。タグに合う分類（本文のあるもの）を
    /// KnowledgeStore から組み立て、配布イベントを発火する。本文自体は使わない
    /// （ダミーはプロンプトを持たないため、配線と可視化の再現が目的）。
    /// 前回と同じ内容なら Unchanged として通知する。
    /// </summary>
    private void DistributeKnowledge(KnowledgeRole role, bool includeIndex = false)
    {
        if (_knowledge is null)
        {
            return;
        }
        try
        {
            var distribution = _knowledge.BuildDistribution(role, includeIndex);
            if (distribution.CategoryTitles.Count == 0 && !includeIndex)
            {
                return;
            }
            var unchanged = _knowledgeHashes.TryGetValue(role, out var previous)
                            && previous == distribution.ContentHash;
            _knowledgeHashes[role] = distribution.ContentHash;
            KnowledgeDistributed?.Invoke(new KnowledgeDistributionInfo(
                role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
        }
        catch
        {
            // 通知・読み込みの失敗で実行を止めない
        }
    }

    /// <summary>
    /// ナレッジ整理役のダミー実装（決定的）。各分類の本文から重複行を取り除き、
    /// 変更があれば更新履歴に残る形で本文を置き換える。統合・分割・矛盾の判断は
    /// 本物の整理役（MAF）が担う。
    /// </summary>
    public Task<KnowledgeCurationResult> CurateKnowledgeAsync(CancellationToken cancellationToken)
    {
        if (_knowledge is null)
        {
            return Task.FromResult(new KnowledgeCurationResult(
                "（ダミー整理）共有ナレッジのストアが無いため、整理は行われませんでした。",
                TokenUsage.Zero));
        }
        var categories = _knowledge.ListCategories();
        try
        {
            KnowledgeDistributed?.Invoke(new KnowledgeDistributionInfo(
                KnowledgeRole.Curator,
                categories.Select(c => c.Title).ToList(),
                Unchanged: false,
                DateTimeOffset.Now));
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
        var changed = new List<string>();
        foreach (var category in categories)
        {
            var body = _knowledge.ReadCategoryBody(category.Id) ?? string.Empty;
            var seen = new HashSet<string>();
            var kept = new List<string>();
            foreach (var line in body.ReplaceLineEndings("\n").Split('\n'))
            {
                var key = line.Trim();
                if (key.Length > 0 && !seen.Add(key))
                {
                    continue;
                }
                kept.Add(line);
            }
            var deduped = string.Join("\n", kept).Trim();
            if (deduped != body.Trim())
            {
                _knowledge.UpdateCategoryBody(
                    category.Id, deduped, KnowledgeRole.Curator,
                    "（ダミー整理）重複行を除去");
                changed.Add(category.Title);
            }
        }
        var summary = changed.Count == 0
            ? $"（ダミー整理）分類 {categories.Count} 件を確認し、重複行は見つかりませんでした。変更なし。"
            : $"（ダミー整理）分類 {categories.Count} 件を確認し、" +
              $"{string.Join("、", changed)} の重複行を除去しました（変更前後は更新履歴に記録済み）。";
        _knowledge.RecordHistory(KnowledgeRole.Curator, "整理を実施（ダミー）", summary);
        return Task.FromResult(new KnowledgeCurationResult(summary, TokenUsage.Zero));
    }

    /// <summary>Execute 中にダミーステップが記録されるたびに発火する（ライブ更新用）。</summary>
    public event Action<AttemptStep>? StepRecorded;

    /// <summary>ダミーは API を呼ばないため発火しない。</summary>
    public event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>ダミー窓口がツール相当の作用を行うときに発火する（窓口チャットのライブ更新用）。</summary>
    public event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled;

    /// <summary>窓口ツール呼び出しの通知（例外は飲み込む）。</summary>
    private void RaiseFrontDeskToolCalled(string toolName)
    {
        try
        {
            FrontDeskToolCalled?.Invoke(new FrontDeskToolCallInfo(toolName));
        }
        catch
        {
            // 通知の失敗で作用を止めない
        }
    }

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
        GoalFramework framework, CancellationToken cancellationToken)
    {
        DistributeKnowledge(KnowledgeRole.Planner);
        var goal = framework.Goal;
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
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken)
    {
        DistributeKnowledge(KnowledgeRole.Planner);
        var roadmap = framework.Roadmap;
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
            ? framework.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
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
        GoalFramework framework, CancellationToken cancellationToken)
    {
        DistributeKnowledge(KnowledgeRole.Planner);
        var goalTitle = framework.Goal.Title;
        // ロードマップがある場合は、候補をステップへ位置順に紐づける
        // （エンジン側で完了済みステップへのリンクは現在のステップへ倒される）。
        var steps = framework.Roadmap?.Steps.OrderBy(s => s.Order).ToList();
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
        if (_proposedFrameworkIds.Add(framework.Id))
        {
            // 検証フィードバックループの再現対象は、その枠組みの最初のサイクルで
            // 選ばれる短期ゴール。同じタイトルのゴールが次サイクル以降も提案される
            // ため、再現は枠組みごとに初回の一度きりにする。
            _feedbackDemoGoalTitles[framework.Id] = proposals[0].Title;
            _feedbackDemoArmedFrameworkIds.Add(framework.Id);
        }
        // ダミーは API を呼ばないためトークン消費は 0
        // 決定的ルール: 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
        // それ以外のサイクルは通常報告として止まらず流れる。
        var nextCycle = framework.CycleCount + 1;
        if (nextCycle % 3 == 0)
        {
            var currentTitle = framework.Goal.Title;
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
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken)
    {
        // ダミーは継続文脈を持たないため、報告の投入は行わない（決定的な再現を保つ）
        return Task.FromResult(TokenUsage.Zero);
    }

    public Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? verificationFeedback,
        CancellationToken cancellationToken)
        => ExecuteAsync(framework, goal, verificationFeedback, null, cancellationToken);

    /// <summary>
    /// ワーカー文脈の継続状態を判定して記録し、表示用ラベルを返す（Issue #29）。
    /// 枠組み＋長期ゴールの版が前回と合えば文脈引き継ぎ、合わなければ新規。
    /// </summary>
    private string TrackWorkerContext(GoalFramework framework, ShortTermGoal goal)
    {
        var label = _workerContextFrameworkId == framework.Id
                    && _workerContextGoalVersion == framework.Goal.Version
            ? _workerContextGoalId == goal.Id
                ? "同一ゴールの文脈継続"
                : "前ゴールから文脈引き継ぎ"
            : "新規文脈";
        _workerContextFrameworkId = framework.Id;
        _workerContextGoalVersion = framework.Goal.Version;
        _workerContextGoalId = goal.Id;
        return label;
    }

    public Task DiscardWorkerSessionAsync(
        string frameworkId, string? goalId, CancellationToken cancellationToken = default)
    {
        if (_workerContextFrameworkId == frameworkId
            && (goalId is null || _workerContextGoalId == goalId))
        {
            _workerContextFrameworkId = null;
            _workerContextGoalId = null;
        }
        return Task.CompletedTask;
    }

    public Task InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default)
    {
        // 中止時はメモリ上の文脈だけ落とす扱い（ダミーでは次回を新規文脈にする）
        if (_workerContextFrameworkId == frameworkId)
        {
            _workerContextFrameworkId = null;
            _workerContextGoalId = null;
        }
        return Task.CompletedTask;
    }

    public Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? verificationFeedback,
        string? feasibilityDirective, CancellationToken cancellationToken)
    {
        DistributeKnowledge(KnowledgeRole.Worker);
        var contextLabel = TrackWorkerContext(framework, goal);
        // 実現可能性の申告の決定的再現（Issue #27）: 実行冒頭（検証フィードバック無し）に、
        // マーカー付き基準があれば作業を始めず申告だけを返す。却下の指示が付いた再実行では
        // 「（申告を退ける）」の申告は繰り返さない（判断に従って実行する）。
        // 「（往復上限）」は指示が付いても申告し続け、往復上限の再現にする。
        if (verificationFeedback is null)
        {
            var declarations = goal.Criteria
                .Where(c => c.Contains("（往復上限）")
                            || feasibilityDirective is null
                            && (c.Contains("（ツールで実現不可能）") || c.Contains("（申告を退ける）")))
                .Select(c => new CriteriaInfeasibilityDeclaration
                {
                    Criterion = c,
                    Reason = "（ダミー申告）与えられたツールではこの基準の証拠を作れません。",
                })
                .ToList();
            if (declarations.Count > 0)
            {
                return Task.FromResult(new ExecutionResult(
                    Succeeded: false,
                    Summary: "（ダミー実行）検証基準の実現可能性を申告しました（作業は未開始）。",
                    Evidence: Array.Empty<string>(),
                    Usage: TokenUsage.Zero,
                    Steps: Array.Empty<AttemptStep>(),
                    InfeasibleCriteria: declarations));
            }
        }
        _executionCounts[goal.Id] = _executionCounts.GetValueOrDefault(goal.Id) + 1;
        if (verificationFeedback is not null)
        {
            // 指摘を受けての再実行: 証跡を補って改善した体にする
            var improved = new ExecutionResult(
                Succeeded: true,
                Summary: $"（ダミー実行・改善版／{contextLabel}）検証の指摘を踏まえて『{goal.Title}』を改善し、証跡を補って再実行しました。",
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
            Summary: $"（ダミー実行／{contextLabel}）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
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

    /// <summary>
    /// 実現可能性の判断のダミー実装（決定的。Issue #27）。
    /// 「（申告を退ける）」の申告だけなら却下し、それ以外は申告された基準を
    /// 実現可能な基準へ修正する。「（往復上限）」は修正後もマーカーを残すため
    /// 申告が繰り返され、エンジンの往復上限で確認待ちになる。
    /// </summary>
    public Task<CriteriaFeasibilityJudgment> JudgeCriteriaFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        DistributeKnowledge(KnowledgeRole.Planner);
        if (declarations.All(d => d.Criterion.Contains("（申告を退ける）")))
        {
            return Task.FromResult(new CriteriaFeasibilityJudgment(
                CriteriaFeasibilityDecision.Rejected,
                "（ダミー判断）ファイル基本ツールの工夫で証拠を作れるため、申告を退けてそのまま実行させます。",
                TokenUsage.Zero));
        }
        var declared = declarations.Select(d => d.Criterion).ToHashSet();
        var revised = goal.Criteria.Select(c => !declared.Contains(c)
            ? c
            : c.Contains("（往復上限）")
                ? c + "（再申告）"
                : "成果物が作成され、ファイル基本ツールで確認できる証拠が提示されている").ToList();
        return Task.FromResult(new CriteriaFeasibilityJudgment(
            CriteriaFeasibilityDecision.RevisedCriteria,
            "（ダミー判断）申告された基準は与えられたツールでは証拠を作れないため、" +
            "作業開始前の是正として実現可能な基準へ修正します。",
            TokenUsage.Zero,
            RevisedCriteria: revised));
    }

    public Task<VerificationResult> VerifyAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken)
    {
        // 検証者へ渡るのは環境系のみ（タグで絞られる）
        DistributeKnowledge(KnowledgeRole.Verifier);
        // 検証フィードバックループの決定的再現: 再現対象ゴールは初回実行の証拠だけでは
        // 「棚卸しメモが作成されている」を確認できないとして落とし、再実行後は合格にする。
        // 構造化判定で返し、参考意見はリトライ指示へ渡らないことも再現に含める。
        if (_feedbackDemoArmedFrameworkIds.Contains(framework.Id)
            && _feedbackDemoGoalTitles.TryGetValue(framework.Id, out var demoTitle)
            && goal.Title == demoTitle
            && _executionCounts.GetValueOrDefault(goal.Id) <= 1)
        {
            _feedbackDemoArmedFrameworkIds.Remove(framework.Id);
            var demoItems = goal.Criteria.Select((criterion, index) => new VerificationItem
            {
                Criterion = criterion,
                Verdict = index == 0
                    ? VerificationVerdict.Unconfirmable
                    : VerificationVerdict.Met,
                Evidence = index == 0
                    ? "（ダミー検証）証拠は成果物参照（dummy://no-artifact）のみ"
                    : "（ダミー検証）提示された証拠から確認できた",
                Missing = index == 0
                    ? "メモのパスと内容の抜粋を証拠に加えてください。"
                    : string.Empty,
            }).ToList();
            var demoOpinions = new List<string>
            {
                "（ダミー参考意見）メモの見出しを整理すると読みやすくなります（合否には関係しません）。",
            };
            return Task.FromResult(new VerificationResult(
                Passed: false,
                Notes: VerificationText.ComposeNotes(demoItems, demoOpinions, null),
                Usage: TokenUsage.Zero,
                Items: demoItems,
                Opinions: demoOpinions));
        }
        var passed = result.Succeeded && goal.Criteria.Count > 0;
        var items = goal.Criteria.Select(criterion => new VerificationItem
        {
            Criterion = criterion,
            Verdict = passed ? VerificationVerdict.Met : VerificationVerdict.Unconfirmable,
            Evidence = passed
                ? "（ダミー検証）提示された証拠から確認できた"
                : "（ダミー検証）証拠不足または検証基準未設定",
            Missing = passed ? string.Empty : "基準を確認できる証拠を提示してください。",
        }).ToList();
        var notes = items.Count > 0
            ? VerificationText.ComposeNotes(items, null, null)
            : "（ダミー検証）証拠不足または検証基準未設定のため不合格。";
        return Task.FromResult(new VerificationResult(
            passed, notes, TokenUsage.Zero, items.Count > 0 ? items : null));
    }

    public Task<EscalationSummaryResult> SummarizeEscalationAsync(
        GoalFramework framework, ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts,
        CancellationToken cancellationToken)
    {
        var result = new EscalationSummaryResult(
            RemainingIssues:
                $"（ダミー）{attempts.Count} 回の試行でも、検証基準の一部が証拠から確認できていません。",
            Recommendation:
                "（ダミー推奨案）不足している証拠を成果物へ追加する方針で承認し、次サイクルで補完させることを推奨します。",
            Usage: TokenUsage.Zero);
        return Task.FromResult(result);
    }

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合、ダミー窓口の作用系は本物の窓口と同じく
    /// ブリッジ（ツール相当）経由でエンジンへ作用する。未設定の場合は解釈結果を
    /// FrontDeskReply の予備フィールドで返すフォールバックになる。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions { get; set; }

    /// <summary>
    /// 窓口チャット（Phase C）のダミー応答。Azure 未設定でもチャット欄を試せるよう、
    /// 状態に基づく定型文で現況を答える。確認応答の解釈は決定的なキーワード判定で行う
    /// （確認待ちがある場合のみ）: 「やり直し／もう一度」→ Retry、「ゴール更新」を含む
    /// → UpdateGoal、「方向修正」で始まる → Redirect（残りをメモにする）、
    /// 「承認」を含む／「そのまま進めて」→ Approve。どれにも当たらなければ応答としては
    /// 解釈しない（曖昧な発話ではエンジンへ渡らない）。
    /// 指示の記録は「指示:／指示：」で始まるか「優先して」を含む発話を対象にする。
    /// ブリッジが設定されている場合は、中止（「中止／止めて」）・一時停止・再開に加え、
    /// 登録簿の操作も決定的キーワードでブリッジ経由で作用させる:
    /// 「ゴール一覧」→ 一覧、「ゴール追加: タイトル（目的: 〜）」→ 追加、
    /// 「切り替え: タイトル」→ 切り替え、「アーカイブ: タイトル」→ アーカイブ、
    /// 「目的更新: 〜」→ アクティブな枠組みの目的（Why）を部分更新。
    /// </summary>
    public async Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        CancellationToken cancellationToken)
    {
        var text = userMessage.Trim();
        // 窓口は指示役兼任のため目次も配る
        DistributeKnowledge(KnowledgeRole.Front, includeIndex: true);
        var pending = state.ActiveFramework?.PendingAttentionReport;

        SupervisorResponseKind? action = null;
        string? note = null;
        if (pending is not null)
        {
            if (text.Contains("やり直し") || text.Contains("もう一度"))
            {
                action = SupervisorResponseKind.Retry;
            }
            else if (text.Contains("ゴール更新") || text.Contains("ゴールを更新"))
            {
                action = SupervisorResponseKind.UpdateGoal;
            }
            else if (text.StartsWith("方向修正"))
            {
                action = SupervisorResponseKind.Redirect;
                note = text["方向修正".Length..].Trim(' ', '　', ':', '：');
            }
            else if (text.Contains("承認") || text.Contains("そのまま進めて")
                     || text.Equals("OK", StringComparison.OrdinalIgnoreCase))
            {
                action = SupervisorResponseKind.Approve;
            }
        }

        string? instruction = null;
        if (action is null
            && (text.StartsWith("指示:") || text.StartsWith("指示：") || text.Contains("優先して")))
        {
            instruction = text;
        }

        // ブリッジがある場合は、作用系を本物の窓口と同じ経路（ツール相当）で適用する
        if (FrontDeskActions is { } bridge)
        {
            string? toolResult = null;
            if (_knowledge is not null && text.Contains("ナレッジ一覧"))
            {
                RaiseFrontDeskToolCalled("knowledge_read");
                toolResult = BuildDummyKnowledgeIndex();
            }
            else if (_knowledge is not null
                     && TryParseRegistryCommand(text, "ナレッジ追記") is { } appendSpec)
            {
                RaiseFrontDeskToolCalled("knowledge_append");
                toolResult = AppendDummyKnowledge(appendSpec);
            }
            else if (text.Contains("ゴール一覧"))
            {
                RaiseFrontDeskToolCalled("list_goals");
                toolResult = await bridge.ListGoalsAsync(cancellationToken);
            }
            else if (TryParseRegistryCommand(text, "ゴール追加") is { } addTitle)
            {
                RaiseFrontDeskToolCalled("add_goal");
                var (title, purpose) = SplitDummyGoalTitleAndPurpose(addTitle);
                toolResult = await bridge.AddGoalAsync(
                    title, null, purpose, cancellationToken);
            }
            else if (TryParseRegistryCommand(text, "切り替え") is { } switchTitle)
            {
                RaiseFrontDeskToolCalled("switch_goal");
                toolResult = await bridge.SwitchGoalAsync(switchTitle, cancellationToken);
            }
            else if (TryParseRegistryCommand(text, "アーカイブ") is { } archiveTitle)
            {
                RaiseFrontDeskToolCalled("archive_goal");
                toolResult = await bridge.ArchiveGoalAsync(archiveTitle, cancellationToken);
            }
            else if (TryParseRegistryCommand(text, "目的更新") is { } purposeWhy)
            {
                RaiseFrontDeskToolCalled("update_goal_purpose");
                // アクティブな枠組みの目的（Why）を部分更新する（深掘りの再現は本物の窓口が担う）
                toolResult = await bridge.UpdateGoalPurposeAsync(
                    null, new GoalPurpose { Why = purposeWhy }, cancellationToken);
            }
            else if (action is { } kind)
            {
                var actionKey = kind switch
                {
                    SupervisorResponseKind.Approve => "approve",
                    SupervisorResponseKind.Redirect => "redirect",
                    SupervisorResponseKind.Retry => "retry",
                    SupervisorResponseKind.UpdateGoal => "update_goal",
                    _ => "approve",
                };
                RaiseFrontDeskToolCalled("respond_attention");
                toolResult = await bridge.RespondAttentionAsync(actionKey, note, cancellationToken);
            }
            else if (instruction is not null)
            {
                RaiseFrontDeskToolCalled("inject_directive");
                toolResult = await bridge.InjectDirectiveAsync(instruction, cancellationToken);
            }
            else if (text.Contains("中止") || text.Contains("止めて"))
            {
                RaiseFrontDeskToolCalled("cancel_current_activity");
                toolResult = await bridge.CancelCurrentActivityAsync(
                    "上司指示による中止（窓口チャット）", cancellationToken);
            }
            else if (text.Contains("一時停止"))
            {
                RaiseFrontDeskToolCalled("pause_framework");
                toolResult = await bridge.PauseFrameworkAsync(cancellationToken);
            }
            else if (text.Contains("再開"))
            {
                RaiseFrontDeskToolCalled("resume_framework");
                toolResult = await bridge.ResumeFrameworkAsync(cancellationToken);
            }

            if (toolResult is not null)
            {
                // 応答を適用した直後は確認待ちが解けているため、サマリー側の確認待ち表示は落とす
                var summary = BuildDummyFrontReply(
                    state, currentPhase, action is not null ? null : pending, null, null);
                return new FrontDeskReply($"（ダミー窓口）{toolResult}\n{summary}", TokenUsage.Zero);
            }
            return new FrontDeskReply(
                BuildDummyFrontReply(state, currentPhase, pending, null, null), TokenUsage.Zero);
        }

        var reply = BuildDummyFrontReply(state, currentPhase, pending, action, instruction);
        return new FrontDeskReply(reply, TokenUsage.Zero, action, note, instruction);
    }

    /// <summary>ダミー窓口の定型応答文を組み立てる（現況サマリー＋解釈結果の宣言）。</summary>
    private static string BuildDummyFrontReply(
        AgentState state, CyclePhase phase, CycleReport? pending,
        SupervisorResponseKind? action, string? instruction)
    {
        var lines = new List<string>();
        if (action is { } applied)
        {
            var label = applied switch
            {
                SupervisorResponseKind.Approve => "承認",
                SupervisorResponseKind.Redirect => "方向修正",
                SupervisorResponseKind.Retry => "やり直し",
                SupervisorResponseKind.UpdateGoal => "ゴール更新",
                _ => applied.ToString(),
            };
            lines.Add($"（ダミー窓口）確認待ちへの応答「{label}」として受け付けました。");
        }
        else if (instruction is not null)
        {
            lines.Add("（ダミー窓口）指示として記録しました。プランナーが今後の提案で参照します。");
        }

        var framework = state.ActiveFramework;
        lines.Add(framework is null
            ? $"アクティブな枠組みはありません（登録簿 {state.Frameworks.Count} 件）。" +
              "「ゴール追加: タイトル」で登録できます。"
            : $"アクティブな枠組みは『{framework.Goal.Title}』" +
              $"（v{framework.Goal.Version}／{FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}、" +
              $"登録簿 {state.Frameworks.Count} 件）です。");
        if (framework?.Roadmap is { } roadmap)
        {
            lines.Add($"ロードマップはステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (roadmap.CurrentStep is { } current
                          ? $"、現在はステップ{current.Order}『{current.Title}』です。"
                          : "しています。"));
        }
        lines.Add($"完了サイクルは {framework?.CycleCount ?? 0} 件、現在のフェーズは {phase} です。" +
                  $"全体の累計トークンは合計 {state.TotalTokens:N0} です。");
        if (pending is not null && action is null)
        {
            lines.Add($"サイクル #{pending.CycleNumber} の報告が確認待ちです。" +
                      "「承認」「方向修正: 内容」「やり直し」「ゴール更新」のいずれかで応答できます。");
        }
        else if (pending is null)
        {
            lines.Add("現在、確認待ちの事項はありません。");
        }
        return string.Join("\n", lines);
    }

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction, CancellationToken cancellationToken)
    {
        // ダミーは継続文脈を持たないため、プランナーへの投入は行わない（状態には記録済み）
        return Task.FromResult(TokenUsage.Zero);
    }

    /// <summary>ダミー窓口の「ナレッジ一覧」応答（目次）。</summary>
    private string BuildDummyKnowledgeIndex()
    {
        var categories = _knowledge!.ListCategories();
        var lines = categories.Select(c =>
            $"- {c.Title}（{c.Id}）: {c.Summary}" +
            $"［配布先: {string.Join("/", c.Roles.Select(KnowledgeRoles.Label))}］{c.CharCount} 文字");
        return "共有ナレッジの目次です。\n" + string.Join("\n", lines) +
               "\n「ナレッジ追記: 分類 | 内容」で追記できます。";
    }

    /// <summary>
    /// ダミー窓口の「ナレッジ追記: 分類 | 内容」を処理する。
    /// 分類と内容の区切りは | （全角｜も可）。書き込みは更新履歴に記録される。
    /// </summary>
    private string AppendDummyKnowledge(string spec)
    {
        var separator = spec.IndexOfAny(new[] { '|', '｜' });
        if (separator <= 0)
        {
            return "形式は「ナレッジ追記: 分類 | 内容」です（例: ナレッジ追記: 環境 | xleak は exe の隣に置く）。";
        }
        var category = spec[..separator].Trim();
        var content = spec[(separator + 1)..].Trim();
        return _knowledge!.AppendKnowledge(category, content, KnowledgeRole.Front);
    }

    /// <summary>「キーワード: 値」形式の登録簿コマンドを解析する（当たらなければ null）。</summary>
    private static string? TryParseRegistryCommand(string text, string keyword)
    {
        foreach (var separator in new[] { ":", "：" })
        {
            var prefix = keyword + separator;
            if (text.StartsWith(prefix))
            {
                var value = text[prefix.Length..].Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    /// <summary>
    /// ダミー窓口のゴール追加で「タイトル（目的: 〜）」形式を分ける。
    /// 目的部分は Why として記録する（深掘りの再現は本物の窓口が担う）。
    /// </summary>
    private static (string Title, GoalPurpose Purpose) SplitDummyGoalTitleAndPurpose(string text)
    {
        foreach (var marker in new[] { "（目的:", "（目的：", "(目的:", "(目的：" })
        {
            var index = text.IndexOf(marker, StringComparison.Ordinal);
            if (index > 0)
            {
                var title = text[..index].Trim();
                var why = text[(index + marker.Length)..].Trim().TrimEnd('）', ')').Trim();
                return (title, new GoalPurpose { Why = why });
            }
        }
        return (text.Trim(), new GoalPurpose());
    }
}
