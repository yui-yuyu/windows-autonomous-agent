using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// 骨格用のダミー実装。MAF／Azure 接続前の配線確認に使う。
/// 決定的な再現ルール:
/// - 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
/// - ロードマップは固定の3ステップを返し、評価は「そのサイクルの短期ゴールが紐づく
///   ステップを、方向確認が軌道上なら完了、軽微な逸脱なら進行中のままにする」規則で
///   進める。そのため素直に回すと4サイクル目（3サイクル目の確認待ちへ承認で応答した後）に
///   長期ゴール達成まで届く。
/// - 方向確認（Issue #30）: 短期ゴールのタイトル／期待成果物に「（重大な逸脱）」が
///   あれば重大な逸脱（確認待ち）、「（逸脱）」があれば軽微な逸脱（プランナー報告で
///   軌道修正）として決定的に再現する。それ以外は軌道上。
/// - ゴールの実現可能性（Issue #27、#30 で再定義）: 短期ゴールのタイトル／期待成果物に
///   マーカーがある場合に決定的に再現する。「（ツールで実現不可能）」は実行冒頭に
///   申告され、プランナー判断で実現可能なゴールへ修正されて完了まで進む。
///   「（申告を退ける）」は申告が却下され、そのまま実行して完了する。
///   「（往復上限）」は修正後もマーカーが残るため申告が繰り返され、往復上限で
///   確認待ちになる。
/// - 共有ナレッジ（Issue #25）: KnowledgeStore が渡された場合、各役割の呼び出しで
///   配布タグに合う分類の配布イベントを発火する（検証者は環境系のみ。フェーズ記録と
///   画面の可視化の配線確認用）。窓口キーワード「ナレッジ追記: 分類 | 内容」で追記、
///   「ナレッジ一覧」で目次を返す。整理役は重複行の除去を決定的に行う。
///   ストアが渡されない場合はナレッジ関連の動作を一切しない。
/// - 停滞検知（Issue #37）: 長期ゴールのタイトルに「（停滞）」があれば、評価で
///   ステップを完了にせず進行中のままにし、3の倍数サイクルの変更提案も出さない。
///   完了ステップ数が増えないまま回り続け、エンジンの停滞検知（既定5サイクル）で
///   確認待ちになる様子を決定的に再現する。
/// - 枠組みメモ（Issue #44）: 実行のたびに記録を枠組みメモへ追記し、
///   framework_note_append のステップとして残す（作業ログファイルは作らない）。
/// - ワーカー文脈の維持（Issue #29）: 実際の文脈は持たないが、枠組み＋長期ゴールの
///   版に紐づく継続状態（新規／同一ゴール継続／前ゴールから引き継ぎ）を追跡し、
///   実行サマリーに明記する。版上げ・破棄（アーカイブ）・無効化（中止）で新規に戻る。
/// </summary>
public sealed class DummyAgentRunner : IAgentRunner
{
    private readonly KnowledgeStore? _knowledge;
    private readonly string? _timingLogDirectory;
    private readonly Dictionary<KnowledgeRole, string> _knowledgeHashes = new();
    // ワーカー文脈の継続状態（Issue #29 の配線確認用）
    private string? _workerContextFrameworkId;
    private int _workerContextGoalVersion;
    private string? _workerContextGoalId;

    public DummyAgentRunner(
        KnowledgeStore? knowledgeStore = null, string? timingLogDirectory = null)
    {
        _knowledge = knowledgeStore;
        _timingLogDirectory = timingLogDirectory;
    }

    /// <summary>API 呼び出し計測の通知（Issue #42。ダミーは決定的な合成記録を出す）。</summary>
    public event Action<ApiCallTiming>? ApiCallMeasured;

    /// <summary>
    /// 計測経路の配線確認用に、API 呼び出し1回分の合成計測記録を出す
    /// （Issue #42）。ダミーはプロンプトを持たないため、文脈内訳は目的と
    /// 共有ナレッジの文字数から組み立て、リクエスト本文の大きさは内訳の
    /// 合計に一致させる。計測ログの追記も本物と同じ経路を通る。
    /// </summary>
    private void Measure(
        string role, string operation, GoalFramework? framework = null,
        long knowledgeChars = 0, long otherChars = 0)
    {
        try
        {
            var breakdown = new List<ContextPartSize>();
            void Add(string label, long chars)
            {
                if (chars > 0)
                {
                    breakdown.Add(new ContextPartSize { Label = label, Chars = chars });
                }
            }
            if (framework is not null)
            {
                Add("目的", string.Join("\n", framework.Purpose.ToPromptLines()).Length);
                Add("今回のプロンプト（その他）",
                    framework.Goal.Title.Length + framework.Goal.Description.Length);
            }
            Add("共有ナレッジ", knowledgeChars);
            Add("今回のプロンプト（その他）", otherChars);
            if (breakdown.Count == 0)
            {
                Add("今回のプロンプト（その他）", 1);
            }
            var timing = new ApiCallTiming
            {
                Role = role,
                Operation = operation,
                StartedAt = DateTimeOffset.Now,
                DurationMilliseconds = 0,
                RequestChars = breakdown.Sum(p => p.Chars),
                ContextBreakdown = breakdown,
            };
            TimingLog.AppendAll(_timingLogDirectory, new[] { timing });
            ApiCallMeasured?.Invoke(timing);
        }
        catch
        {
            // 計測の失敗で実行を止めない
        }
    }

    /// <summary>役割へ共有ナレッジが配布されたときに発火する（可視化用）。</summary>
    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;

    /// <summary>
    /// 共有ナレッジの配布を再現する。タグに合う分類（本文のあるもの）を
    /// KnowledgeStore から組み立て、配布イベントを発火する。本文自体は使わない
    /// （ダミーはプロンプトを持たないため、配線と可視化の再現が目的）。
    /// 前回と同じ内容なら Unchanged として通知する。
    /// </summary>
    private long DistributeKnowledge(KnowledgeRole role, bool includeIndex = false)
    {
        if (_knowledge is null)
        {
            return 0;
        }
        try
        {
            var distribution = _knowledge.BuildDistribution(role, includeIndex);
            if (distribution.CategoryTitles.Count == 0 && !includeIndex)
            {
                return 0;
            }
            var unchanged = _knowledgeHashes.TryGetValue(role, out var previous)
                            && previous == distribution.ContentHash;
            _knowledgeHashes[role] = distribution.ContentHash;
            KnowledgeDistributed?.Invoke(new KnowledgeDistributionInfo(
                role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
            return distribution.Section.Length;
        }
        catch
        {
            // 通知・読み込みの失敗で実行を止めない
            return 0;
        }
    }

    /// <summary>
    /// ナレッジ整理役のダミー実装（決定的）。各分類の本文から重複行を取り除き、
    /// 変更があれば更新履歴に残る形で本文を置き換える。統合・分割・矛盾の判断は
    /// 本物の整理役（MAF）が担う。
    /// </summary>
    public Task<KnowledgeCurationResult> CurateKnowledgeAsync(CancellationToken cancellationToken)
    {
        Measure("整理役", "ナレッジ整理");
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
        Measure("プランナー", "ロードマップ生成", framework,
            DistributeKnowledge(KnowledgeRole.Planner));
        var goal = framework.Goal;
        // 成果物ファイルが不要な目的では、完了条件にファイル作成を必須にしない（Issue #48）
        var artifactNeeded = framework.Purpose.ArtifactFileNeeded;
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
    }

    public Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken)
    {
        Measure("プランナー", "ロードマップ評価", framework,
            DistributeKnowledge(KnowledgeRole.Planner));
        var roadmap = framework.Roadmap;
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
            ? framework.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
            : null;
        var onTrack = report.DirectionCheck?.OnTrack ?? report.Outcome == ShortTermGoalStatus.Completed;
        // 停滞マーカー（Issue #37）: ステップを完了にせず、進捗が止まった状態を再現する
        var stagnant = framework.Goal.Title.Contains("（停滞）");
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
            $"（ダミー申し送り）長期ゴール『{framework.Goal.Title}』について、" +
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
    }

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        GoalFramework framework, CancellationToken cancellationToken)
    {
        Measure("プランナー", "提案", framework,
            DistributeKnowledge(KnowledgeRole.Planner));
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
                ExpectedArtifact: framework.Purpose.ArtifactFileNeeded
                    ? "現状メモ（Markdown）" : "現状の要点（報告に含める）",
                BudgetSteps: 10,
                RoadmapStepId: StepIdAt(0)),
            new ShortTermGoalProposal(
                Title: "対象フォルダの文書抽出と要約レポート作成",
                Rationale: "最初のスキル doc-summary の実地確認",
                ExpectedArtifact: framework.Purpose.ArtifactFileNeeded
                    ? "要約レポート（Markdown）" : "要約結果（報告に含める）",
                BudgetSteps: 20,
                SkillName: "doc-summary",
                RoadmapStepId: StepIdAt(1)),
        };
        // ダミーは API を呼ばないためトークン消費は 0
        // 決定的ルール: 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
        // それ以外のサイクルは通常報告として止まらず流れる。
        var nextCycle = framework.CycleCount + 1;
        // 停滞マーカー（Issue #37）では変更提案の確認待ちを挟まず、停滞検知まで回し続ける
        if (nextCycle % 3 == 0 && !goalTitle.Contains("（停滞）"))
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
        Measure("プランナー", "結果報告", framework);
        // ダミーは継続文脈を持たないため、報告の投入は行わない（決定的な再現を保つ）
        return Task.FromResult(TokenUsage.Zero);
    }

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
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        Measure("ワーカー", "実行", framework,
            DistributeKnowledge(KnowledgeRole.Worker),
            goal.Title.Length + goal.ExpectedArtifact.Length);
        var contextLabel = TrackWorkerContext(framework, goal);
        // ゴールの実現可能性の申告の決定的再現（Issue #27、#30 で再定義）:
        // 実行冒頭に、タイトル／期待成果物へマーカー付きのゴールがあれば作業を
        // 始めず申告だけを返す。却下の指示が付いた再実行では「（申告を退ける）」の
        // 申告は繰り返さない（判断に従って実行する）。「（往復上限）」は指示が
        // 付いても申告し続け、往復上限の再現にする。
        var markerText = goal.Title + "／" + goal.ExpectedArtifact;
        var declares = markerText.Contains("（往復上限）")
                       || feasibilityDirective is null
                       && (markerText.Contains("（ツールで実現不可能）")
                           || markerText.Contains("（申告を退ける）"));
        if (declares)
        {
            var declarations = new List<CriteriaInfeasibilityDeclaration>
            {
                new()
                {
                    Criterion = goal.ExpectedArtifact,
                    Reason = "（ダミー申告）与えられたツールではこのゴールを実現できません。",
                },
            };
            return Task.FromResult(new ExecutionResult(
                Succeeded: false,
                Summary: "（ダミー実行）ゴールの実現可能性を申告しました（作業は未開始）。",
                Evidence: Array.Empty<string>(),
                Usage: TokenUsage.Zero,
                Steps: Array.Empty<AttemptStep>(),
                GoalInfeasibility: declarations));
        }
        // 記録は作業ログファイルではなく枠組みメモへ残す（Issue #44。
        // 本物のワーカーが framework_note_append を呼ぶ経路の決定的な再現）
        var noteTool = new FrameworkNoteToolFunctions(framework, "ワーカー");
        var noteResult = noteTool.AppendFrameworkNote(
            $"（ダミーメモ）短期ゴール『{goal.Title}』の棚卸し: a.xlsx / b.pdf / c.docx の3件を確認。");
        var result = new ExecutionResult(
            Succeeded: true,
            Summary: $"（ダミー実行／{contextLabel}）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
            Evidence: new[] { "dummy://inventory-memo" },
            Usage: TokenUsage.Zero,
            Steps: DummySteps(
                ("file_list", "dir=., pattern=*", "3 件: a.xlsx / b.pdf / c.docx"),
                ("framework_note_append", "content: （ダミーメモ）棚卸し結果",
                    noteResult)));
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
    /// 実現可能性の判断のダミー実装（決定的。Issue #27、#30 で再定義）。
    /// 「（申告を退ける）」の申告だけなら却下し、それ以外は期待成果物を
    /// 実現可能な形へ修正する。「（往復上限）」は修正後もマーカーを残すため
    /// 申告が繰り返され、エンジンの往復上限で確認待ちになる。
    /// </summary>
    public Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        Measure("プランナー", "実現可能性判断", framework,
            DistributeKnowledge(KnowledgeRole.Planner));
        var markerText = goal.Title + "／" + goal.ExpectedArtifact;
        if (markerText.Contains("（申告を退ける）")
            && !markerText.Contains("（ツールで実現不可能）")
            && !markerText.Contains("（往復上限）"))
        {
            return Task.FromResult(new GoalFeasibilityJudgment(
                CriteriaFeasibilityDecision.Rejected,
                "（ダミー判断）ファイル基本ツールの工夫で実現できるため、申告を退けてそのまま実行させます。",
                TokenUsage.Zero));
        }
        var revisedArtifact = markerText.Contains("（往復上限）")
            ? goal.ExpectedArtifact + "（再申告）"
            : framework.Purpose.ArtifactFileNeeded
                ? "成果物（Markdown）。ファイル基本ツールで作成・確認できる形にする"
                : "結果の報告テキスト。ファイル基本ツールで確認できる形にする";
        return Task.FromResult(new GoalFeasibilityJudgment(
            CriteriaFeasibilityDecision.RevisedCriteria,
            "（ダミー判断）申告されたゴールは与えられたツールでは実現できないため、" +
            "作業開始前の是正として実現可能な期待成果物へ修正します。",
            TokenUsage.Zero,
            RevisedExpectedArtifact: revisedArtifact));
    }

    /// <summary>
    /// 方向確認のダミー実装（決定的。Issue #30）。短期ゴールのタイトル／期待成果物に
    /// 「（重大な逸脱）」があれば重大な逸脱、「（逸脱）」があれば軽微な逸脱として
    /// 再現し、それ以外は軌道上とする。品質や細部の合否は判定しない。
    /// </summary>
    public Task<DirectionCheckResult> CheckDirectionAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken)
    {
        // 検証者へ渡るのは環境系のみ（タグで絞られる）
        Measure("検証者", "方向確認", framework,
            DistributeKnowledge(KnowledgeRole.Verifier),
            result.Summary.Length);
        var markerText = goal.Title + "／" + goal.ExpectedArtifact;
        if (markerText.Contains("（重大な逸脱）"))
        {
            var reason = "（ダミー方向確認）作業が目的と無関係な方向へ進んでいます。";
            var evidence = "（ダミー方向確認）作業概要と成果物の所在が短期ゴールの狙いと一致しません。";
            return Task.FromResult(new DirectionCheckResult(
                OnTrack: false,
                Severity: DriftSeverity.Major,
                DriftReason: reason,
                Evidence: evidence,
                Notes: DirectionText.ComposeNotes(false, DriftSeverity.Major, reason, evidence),
                Usage: TokenUsage.Zero));
        }
        if (markerText.Contains("（逸脱）"))
        {
            var reason = "（ダミー方向確認）作業の一部が現在のステップの範囲から外れています。";
            var evidence = "（ダミー方向確認）成果物の所在の一部が短期ゴールの狙いとずれています。";
            return Task.FromResult(new DirectionCheckResult(
                OnTrack: false,
                Severity: DriftSeverity.Minor,
                DriftReason: reason,
                Evidence: evidence,
                Notes: DirectionText.ComposeNotes(false, DriftSeverity.Minor, reason, evidence),
                Usage: TokenUsage.Zero));
        }
        var onTrackEvidence = "（ダミー方向確認）作業概要と証拠が目的・短期ゴールの狙いに沿っています（成果物ファイルの有無は根拠にしません）。";
        return Task.FromResult(new DirectionCheckResult(
            OnTrack: true,
            Severity: DriftSeverity.None,
            DriftReason: string.Empty,
            Evidence: onTrackEvidence,
            Notes: DirectionText.ComposeNotes(true, DriftSeverity.None, string.Empty, onTrackEvidence),
            Usage: TokenUsage.Zero));
    }

    /// <summary>
    /// 報告配達文のダミー生成（Issue #38）。本物の窓口は会話文脈から文面を
    /// 書くが、ダミーは会話文脈に寄せた定型文で材料をそのまま伝える。
    /// </summary>
    public Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken)
    {
        Measure("窓口", "報告配達文生成", otherChars: request.MaterialText.Length);
        var opening = request.Kind switch
        {
            ReportDeliveryKind.Completed => "依頼の作業が終わりました。",
            ReportDeliveryKind.AttentionRequired =>
                "確認をお願いしたいことがあります。" +
                "承認／方向修正／やり直し／ゴール更新のどれで進めるか教えてください。",
            _ => "エラーで止まってしまいました。再開を指示してもらえれば再起動します。",
        };
        var material = StripDeliveryHeadline(request.Kind, request.MaterialText);
        var title = string.IsNullOrWhiteSpace(request.FrameworkTitle)
            ? string.Empty
            : $"『{request.FrameworkTitle}』について、";
        var text = string.IsNullOrWhiteSpace(material)
            ? $"{title}{opening}"
            : $"{title}{opening}\n{material}";
        return Task.FromResult<FrontDeskReply?>(
            new FrontDeskReply(text, TokenUsage.Zero));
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
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken)
    {
        // 入口ごとに使えるツールを絞る（Issue #33）。本物の窓口はツール自体を
        // 渡さない形で制限し、ダミーはキーワード分岐の入口で同じ制限を再現する
        bool Allowed(string toolName) => conversation.Channel.IsToolAllowed(toolName);
        var text = userMessage.Trim();
        // 窓口は指示役兼任のため目次も配る
        Measure("窓口", "窓口チャット", state.ActiveFramework,
            DistributeKnowledge(KnowledgeRole.Front, includeIndex: true),
            userMessage.Length);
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
            if (_knowledge is not null && Allowed("knowledge_read") && text.Contains("ナレッジ一覧"))
            {
                RaiseFrontDeskToolCalled("knowledge_read");
                toolResult = BuildDummyKnowledgeIndex();
            }
            else if (_knowledge is not null && Allowed("knowledge_append")
                     && TryParseRegistryCommand(text, "ナレッジ追記") is { } appendSpec)
            {
                RaiseFrontDeskToolCalled("knowledge_append");
                toolResult = AppendDummyKnowledge(appendSpec);
            }
            else if (Allowed("get_framework_report")
                     && (text.Contains("実施内容") || text.Contains("報告確認")))
            {
                RaiseFrontDeskToolCalled("get_framework_report");
                toolResult = await bridge.GetFrameworkReportAsync(null, cancellationToken);
            }
            else if (Allowed("list_goals") && text.Contains("ゴール一覧"))
            {
                RaiseFrontDeskToolCalled("list_goals");
                toolResult = await bridge.ListGoalsAsync(cancellationToken);
            }
            else if (Allowed("add_goal")
                     && TryParseRegistryCommand(text, "ゴール追加") is { } addTitle)
            {
                RaiseFrontDeskToolCalled("add_goal");
                var (title, purpose) = SplitDummyGoalTitleAndPurpose(addTitle);
                toolResult = await bridge.AddGoalAsync(
                    title, null, purpose, cancellationToken);
            }
            else if (Allowed("reopen_goal")
                     && TryParseRegistryCommand(text, "ゴール再開") is { } reopenTitle)
            {
                RaiseFrontDeskToolCalled("reopen_goal");
                toolResult = await bridge.ReopenGoalAsync(
                    reopenTitle, null, null, "追加の依頼による再開（ダミー窓口）",
                    new GoalPurpose(), cancellationToken);
            }
            else if (Allowed("derive_goal")
                     && TryParseRegistryCommand(text, "派生追加") is { } deriveSpec)
            {
                RaiseFrontDeskToolCalled("derive_goal");
                var parts = deriveSpec.Split('|', 2,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                toolResult = parts.Length == 2
                    ? await bridge.DeriveGoalAsync(
                        parts[0], parts[1], null, new GoalPurpose(), cancellationToken)
                    : "形式は「派生追加: 派生元タイトル | 新タイトル」です。";
            }
            else if (Allowed("switch_goal")
                     && TryParseRegistryCommand(text, "切り替え") is { } switchTitle)
            {
                RaiseFrontDeskToolCalled("switch_goal");
                toolResult = await bridge.SwitchGoalAsync(switchTitle, cancellationToken);
            }
            else if (Allowed("archive_goal")
                     && TryParseRegistryCommand(text, "アーカイブ") is { } archiveTitle)
            {
                RaiseFrontDeskToolCalled("archive_goal");
                toolResult = await bridge.ArchiveGoalAsync(archiveTitle, cancellationToken);
            }
            else if (Allowed("list_schedules") && text.Contains("スケジュール一覧"))
            {
                RaiseFrontDeskToolCalled("list_schedules");
                toolResult = await bridge.ListSchedulesAsync(cancellationToken);
            }
            else if (Allowed("add_schedule")
                     && TryParseRegistryCommand(text, "スケジュール追加") is { } scheduleSpec)
            {
                RaiseFrontDeskToolCalled("add_schedule");
                toolResult = await AddDummyScheduleAsync(bridge, scheduleSpec, cancellationToken);
            }
            else if (Allowed("cancel_schedule")
                     && TryParseRegistryCommand(text, "スケジュール取消") is { } cancelTitle)
            {
                RaiseFrontDeskToolCalled("cancel_schedule");
                toolResult = await bridge.CancelScheduleAsync(cancelTitle, cancellationToken);
            }
            else if (Allowed("update_goal_purpose")
                     && TryParseRegistryCommand(text, "目的更新") is { } purposeWhy)
            {
                RaiseFrontDeskToolCalled("update_goal_purpose");
                // アクティブな枠組みの目的（Why）を部分更新する（深掘りの再現は本物の窓口が担う）
                toolResult = await bridge.UpdateGoalPurposeAsync(
                    null, new GoalPurpose { Why = purposeWhy }, cancellationToken);
            }
            else if (Allowed("respond_attention") && action is { } kind)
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
            else if (Allowed("inject_directive") && instruction is not null)
            {
                RaiseFrontDeskToolCalled("inject_directive");
                toolResult = await bridge.InjectDirectiveAsync(instruction, cancellationToken);
            }
            else if (Allowed("cancel_current_activity")
                     && (text.Contains("中止") || text.Contains("止めて")))
            {
                RaiseFrontDeskToolCalled("cancel_current_activity");
                toolResult = await bridge.CancelCurrentActivityAsync(
                    "上司指示による中止（窓口チャット）", cancellationToken);
            }
            else if (Allowed("pause_framework") && text.Contains("一時停止"))
            {
                RaiseFrontDeskToolCalled("pause_framework");
                toolResult = await bridge.PauseFrameworkAsync(cancellationToken);
            }
            else if (Allowed("resume_framework") && text.Contains("再開"))
            {
                RaiseFrontDeskToolCalled("resume_framework");
                toolResult = await bridge.ResumeFrameworkAsync(cancellationToken);
            }

            if (toolResult is not null)
            {
                return new FrontDeskReply(
                    $"（ダミー窓口）{StripInternalMemo(toolResult)}", TokenUsage.Zero);
            }
            return new FrontDeskReply(
                BuildDummyFrontReply(state, currentPhase, runState, loopError,
                    pending, null, null, text),
                TokenUsage.Zero);
        }

        var reply = BuildDummyFrontReply(
            state, currentPhase, runState, loopError, pending, action, instruction, text);
        return new FrontDeskReply(reply, TokenUsage.Zero, action, note, instruction);
    }

    /// <summary>
    /// 挨拶・呼びかけだけの発話か（Issue #43。本物の窓口と同じく、挨拶には
    /// 状況報告ではなく挨拶を返す）。短い発話に限る。
    /// </summary>
    private static bool IsDummyGreeting(string text)
    {
        if (text.Length > 12)
        {
            return false;
        }
        string[] greetings =
        {
            "もしもし", "こんにちは", "こんばんは", "おはよう", "やあ", "どうも",
            "お疲れ", "おつかれ", "聞こえる", "聞こえますか", "hello", "hi",
        };
        return greetings.Any(g => text.Contains(g, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>状況・進捗を聞く発話か。状況サマリーはこの場合だけ返す（Issue #43）。</summary>
    private static bool IsDummyStatusQuery(string text)
    {
        string[] keywords =
        {
            "状況", "進捗", "状態", "どうなって", "何してる", "なにしてる",
            "稼働", "トークン", "確認待ち",
        };
        return keywords.Any(text.Contains);
    }

    /// <summary>
    /// ダミー窓口の定型応答文を組み立てる。挨拶には挨拶を返し、現況サマリーは
    /// 状況を聞かれたときだけ返す（Issue #43。本物の窓口の作法に合わせる）。
    /// </summary>
    private static string BuildDummyFrontReply(
        AgentState state, CyclePhase phase, EngineRunState runState, string? loopError,
        CycleReport? pending, SupervisorResponseKind? action, string? instruction,
        string userText)
    {
        if (action is null && instruction is null && IsDummyGreeting(userText))
        {
            return "（ダミー窓口）もしもし、聞こえています。" +
                   "何かお手伝いしましょうか？";
        }
        if (action is not null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。その内容で進めます。";
        }
        if (instruction is not null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。今後の作業に反映します。";
        }
        if (action is null && instruction is null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。作業の依頼や、状況の確認をどうぞ。" +
                   "ダミー窓口では「ゴール追加: タイトル」の形式でも受け付けます。";
        }
        var lines = new List<string>();
        if (action is not null)
        {
            lines.Add("（ダミー窓口）承知しました。その内容で進めます。");
        }
        else if (instruction is not null)
        {
            lines.Add("（ダミー窓口）承知しました。今後の作業に反映します。");
        }

        var framework = state.ActiveFramework;
        lines.Add(framework is null
            ? $"いま進めている作業はありません（受け付け済みの依頼は {state.Frameworks.Count} 件）。" +
              "「ゴール追加: タイトル」で依頼できます。"
            : $"いま進めているのは『{framework.Goal.Title}』" +
              $"（{FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}、" +
              $"受け付け済みの依頼は {state.Frameworks.Count} 件）です。");
        if (framework?.Roadmap is { } roadmap)
        {
            lines.Add($"進捗は {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (roadmap.CurrentStep is { } current
                          ? $"、現在は『{current.Title}』です。"
                          : "しています。"));
        }
        lines.Add($"完了した作業単位は {framework?.CycleCount ?? 0} 件、現在の段階は {phase} です。" +
                  $"全体の累計トークンは合計 {state.TotalTokens:N0} です。");
        lines.Add($"稼働状態は {FrontStatusSnapshot.RunStateLabel(runState)}" +
                  (runState == EngineRunState.Error && loopError is not null
                      ? $"（{loopError}。「再開」でループを再起動できます）"
                      : runState == EngineRunState.Paused
                          ? "（「再開」で再開できます）"
                          : string.Empty) + "です。");
        if (pending is not null && action is null)
        {
            lines.Add("確認をお願いしている事項があります。" +
                      "「承認」「方向修正: 内容」「やり直し」「ゴール更新」のいずれかで応答できます。");
        }
        else if (pending is null)
        {
            lines.Add("現在、確認をお願いしている事項はありません。");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 配達材料の先頭にある見出しを取り除く。ダミーの冒頭文と材料の見出しが
    /// 同じ内容を繰り返さないようにするため。本文の改行や字下げは保つ。
    /// </summary>
    private static string StripDeliveryHeadline(
        ReportDeliveryKind kind, string materialText)
    {
        var material = (materialText ?? string.Empty).Trim();
        if (kind == ReportDeliveryKind.LoopError)
        {
            const string prefix = "エラーで止まってしまいました。理由は";
            const string suffix = "再開を指示してもらえれば再起動します";
            if (material.StartsWith(prefix, StringComparison.Ordinal))
            {
                var reason = material[prefix.Length..];
                var suffixIndex = reason.IndexOf(suffix, StringComparison.Ordinal);
                if (suffixIndex >= 0)
                {
                    reason = reason[..suffixIndex].Trim();
                }
                return reason.Length == 0 ? string.Empty : $"理由は{reason}";
            }
            return material;
        }

        string[] headlines =
        {
            "依頼の作業が完了しました。",
            "定時実行の今回分が完了しました。",
            "確認をお願いしたい事項があります。",
        };
        foreach (var headline in headlines)
        {
            if (material.StartsWith(headline, StringComparison.Ordinal))
            {
                return material[headline.Length..].TrimStart('\r', '\n');
            }
        }
        return material;
    }

    /// <summary>
    /// ツール結果に含まれる「（内部メモ: ...）」を取り除く。本物の窓口は
    /// 指示文で内部メモを相手へ出さない作法だが、ダミーは結果文をそのまま
    /// 返すため、ここで落とす。
    /// </summary>
    private static string StripInternalMemo(string toolResult)
    {
        var result = toolResult;
        while (true)
        {
            var start = result.IndexOf("（内部メモ:", StringComparison.Ordinal);
            if (start < 0)
            {
                return result.Trim();
            }
            var end = result.IndexOf('）', start);
            if (end < 0)
            {
                return result[..start].Trim();
            }
            result = result[..start] + result[(end + 1)..];
        }
    }

    public Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction, CancellationToken cancellationToken)
    {
        Measure("プランナー", "上司指示の投入", framework,
            otherChars: instruction.Text.Length);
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

    /// <summary>
    /// ダミー窓口の「スケジュール追加: [一回限り] 曜日 時刻 タイトル（目的: 〜）」を処理する。
    /// 例: スケジュール追加: 月 09:00 週次レポートを作成する
    /// 解釈は本物の窓口が担うため、ここでは決定的な形式だけを受ける。
    /// </summary>
    private static async Task<string> AddDummyScheduleAsync(
        IFrontDeskActions bridge, string spec, CancellationToken cancellationToken)
    {
        var parts = spec.Split(new[] { ' ', '　' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var recurrence = "weekly";
        var index = 0;
        if (parts.Length > 0 && parts[0] is "一回限り" or "1回限り")
        {
            recurrence = "once";
            index = 1;
        }
        if (parts.Length < index + 3)
        {
            return "形式は「スケジュール追加: 曜日 時刻 タイトル」です" +
                   "（例: スケジュール追加: 月 09:00 週次レポートを作成する）。" +
                   "一回限りは先頭に「一回限り」を付けます。";
        }
        var daysOfWeek = parts[index];
        var timeOfDay = parts[index + 1];
        var (title, purpose) = SplitDummyGoalTitleAndPurpose(
            string.Join(" ", parts.Skip(index + 2)));
        return await bridge.AddScheduleAsync(
            title, null, purpose, daysOfWeek, timeOfDay, recurrence, null,
            cancellationToken);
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
