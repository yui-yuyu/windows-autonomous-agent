using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// プランナー（ロードマップ生成・短期ゴール提案・評価・報告受領・
/// 実現可能性判断）の MAF 実装。インスタンスは枠組みごとに作られ、
/// 生成時に GoalFramework 実体が固定される（Issue #53 続き）。
/// セッション履歴の保存・復元は所有者である組み立て側（レジストリ）が
/// 作った PlannerSession が担い、ここへ注入される。エージェントは
/// 呼び出しごとに組み立て、Runner は実行と応答解釈をセッションに渡す。
/// </summary>
internal sealed class PlannerRunner : IPlannerRunner
{
    private readonly AgentSettings _settings;
    private readonly ToolSetup? _toolSetup;
    private readonly IAgentCallObserver _observer;
    private readonly AgentCallExecutor _executor;
    private readonly KnowledgeDistributor _distributor;
    private readonly MafOneShotRunner _oneShot;
    private readonly GoalFramework _framework;
    private readonly PlannerSession _session;

    public string FrameworkId => _framework.Id;

    internal PlannerRunner(
        AgentSettings settings, ToolSetup? toolSetup, IAgentCallObserver observer,
        AgentCallExecutor executor, KnowledgeDistributor distributor,
        MafOneShotRunner oneShot, GoalFramework framework, PlannerSession session)
    {
        _settings = settings;
        _toolSetup = toolSetup;
        _observer = observer;
        _executor = executor;
        _distributor = distributor;
        _oneShot = oneShot;
        _framework = framework;
        _session = session;
    }

    /// <summary>
    /// エージェントを組み立て、保存ファイルから履歴を読み込んで1ターン実行し、
    /// 応答テキストとトークン使用量を返す。実行後は履歴を保存する。
    /// 呼び出し種別は継続セッション用を渡し、
    /// 応答解釈失敗時の単発再試行とログ上で区別できるようにする。
    /// </summary>
    private async Task<(string Text, TokenUsage Usage)> RunPlannerAsync(
        AgentCallKind callKind, string prompt, CancellationToken cancellationToken,
        bool includeKnowledge = false)
    {
        return await _session.RunTurnAsync(
            (prepared, distribution, token) =>
            {
                if (includeKnowledge)
                {
                    prompt = KnowledgeDistributor.WithKnowledge(prompt,
                        _distributor.KnowledgeSectionFor(
                            KnowledgeRole.Planner, distribution, prepared.GoalVersion));
                }
                return _executor.RunObservedAsync(
                    prepared.Agent, prepared.Session, prompt, callKind,
                    PlannerPrompts.PlannerCompactionMarker, CompactionRole.Planner,
                    includeScopeTotal: true, token,
                    // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
                    onCompactionDetected: _ => distribution.Forget());
            },
            run => (AgentResponseText.ExtractFinalText(run.Response), run.Usage),
            cancellationToken);
    }

    /// <summary>
    /// ワーカーに実際に渡る道具の一覧を、プランナー向けのテキストに組み立てる
    /// （Issue #27）。ファイル基本ツールは常時、CLIツールはスキルが宣言したものだけが
    /// 渡り、検証NG（未配置・エラー）のツールは渡らない。ゴールを立てる側が
    /// 「その道具で作れる証拠か」を判断できるよう、使用可否と理由まで含める。
    /// スキル未指定のゴールではファイル基本ツールのみになることも明示する。
    /// </summary>
    private string BuildWorkerToolCatalog(IReadOnlyList<SkillMetadata> skills)
    {
        var lines = new List<string>
        {
            "- ファイル基本ツール（スキル有無にかかわらず常時）: " +
            "file_list（ファイル一覧）／file_read（テキスト読み、行範囲指定可）／" +
            "file_write（テキスト書き出し）／file_replace_regex（正規表現置換）。" +
            "対象は共有領域（作業ルート、読み取りのみ）と枠組み専用フォルダ（読み書き）で、" +
            "バイナリ形式（Excel/PDF等）の中身は直接読めない",
            "- 枠組みメモツール（常時）: framework_note_append（記録を枠組みの状態へ直接残す。" +
            "作業ログ・中間メモはファイルではなくこちらへ書く）",
            "- スキルを指定しないゴール: ファイル基本ツールのみ（CLIツールは使えない）",
        };
        if (skills.Count == 0)
        {
            lines.Add("- 利用可能なスキル: （なし）");
            return string.Join("\n", lines);
        }
        foreach (var skill in skills)
        {
            var cliTools = skill.Tools
                .Where(id => !id.Equals(CliToolDescriptors.FileToolId, StringComparison.OrdinalIgnoreCase))
                .Select(DescribeCliToolAvailability)
                .ToList();
            lines.Add($"- スキル {skill.Name}: {skill.Description}" +
                      $"（使えるCLIツール: {(cliTools.Count == 0 ? "なし（ファイル基本ツールのみ）" : string.Join("、", cliTools))}）");
        }
        return string.Join("\n", lines);
    }

    /// <summary>CLIツール1件の説明と使用可否（検証結果つき）を1行にする。</summary>
    private string DescribeCliToolAvailability(string toolId)
    {
        if (_toolSetup is null || !_toolSetup.Registry.TryGet(toolId, out var def))
        {
            return $"{toolId}（台帳に未登録のため使用不可）";
        }
        // tools.json の説明には配置方法などの運用メモも含まれるため、
        // プランナーへは先頭部分だけを渡す（実現可能性の判断には用途が分かれば足りる）
        var description = string.IsNullOrWhiteSpace(def.Description)
            ? def.DisplayName
            : MafJson.Truncate(def.Description.ReplaceLineEndings(" "));
        if (_toolSetup.IsUsable(toolId))
        {
            return $"{toolId}（{description}／使用可）";
        }
        var status = _toolSetup.GetStatus(toolId);
        return $"{toolId}（{description}／検証NGのため使用不可: {status.Status}）";
    }

    public async Task<RoadmapCreationResult> CreateRoadmapAsync(
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerRoadmap.BeginTimingScope();
        var goal = _framework.Goal;
        var body = $"""
            次の長期ゴールを、達成までのロードマップに分解してください。
            - 長期ゴール: 『{goal.Title}』（v{goal.Version}）
            - 長期ゴールの説明: {goal.Description}
            {MafPromptSections.PurposeSection(_settings, _framework)}
            {MafPromptSections.FrameworkNotesSection(_framework)}
            {_settings.ResolvedWorkFolders.PromptLine()}
            ステップと完了条件は目的に沿って定め、非ゴールに踏み込むステップは作らないでください。
            """;
        // プランナーの継続セッションで生成する。エラーが出たら単発で無理に
        // 続けず、履歴を保存せずに例外を上へ返す（Issue #53 続き）。応答を解釈
        // できない場合だけ、セッションのエラーではないため単発で再試行する。
        string text;
        TokenUsage usage;
        RoadmapDto? dto;
        try
        {
            (text, usage) = await RunPlannerAsync(
                AgentCallKind.PlannerRoadmap,
                "【依頼種別: ロードマップ生成】\n" + body,
                cancellationToken, includeKnowledge: true);
            dto = TryParseRoadmap(text);
            if (dto is null)
            {
                _observer.OnDiagnosticLog("プランナーのロードマップ生成応答を解釈できなかったため、この回は単発セッションで再試行します。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog($"プランナーの実行でエラーのため、ロードマップ生成を止めます: {ex.Message}");
            throw;
        }
        if (dto is null)
        {
            (text, usage) = await _oneShot.RunOnceAsync(
                AgentCallKind.PlannerRoadmapOneShot, PlannerPrompts.RoadmapInstructions,
                KnowledgeDistributor.WithKnowledge(body, _distributor.KnowledgeSectionFor(KnowledgeRole.Planner)),
                cancellationToken, _settings.ResolvedReasoningEffortPlanner);
            dto = TryParseRoadmap(text)
                ?? throw new InvalidOperationException(
                    $"ロードマップの応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
        }
        var steps = dto.Steps
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .Take(10)
            .Select((s, index) => new RoadmapStep
            {
                Order = index + 1,
                Title = s.Title.Trim(),
                CompletionCriteria = s.CompletionCriteria
                    .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
            })
            .ToList();
        if (steps.Count == 0)
        {
            throw new InvalidOperationException("ロードマップのステップが生成されませんでした。");
        }
        var roadmap = new Roadmap
        {
            GoalId = goal.Id,
            GoalVersion = goal.Version,
            Version = 1,
            Steps = steps,
        };
        var goalCriteria = dto.GoalCompletionCriteria
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        return new RoadmapCreationResult(roadmap, goalCriteria, usage);
    }

    public async Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        CycleReport report, CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerRoadmapEvaluation.BeginTimingScope();
        var roadmap = _framework.Roadmap
            ?? throw new InvalidOperationException("ロードマップが無いため評価できません。");
        var goal = _framework.Goal;
        var body = $"""
            ロードマップの進捗を評価してください。
            - 長期ゴール: 『{goal.Title}』（v{goal.Version}）
            {MafPromptSections.PurposeSection(_settings, _framework)}
            {MafPromptSections.FrameworkNotesSection(_framework)}
            - 長期ゴールの完了条件:
            {(goal.CompletionCriteria.Count == 0 ? "（未設定）" : string.Join("\n", goal.CompletionCriteria.Select(c => $"  - {c}")))}
            - ロードマップ（ステップと現在の状態）:
            {string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"  - ステップ{s.Order} [id: {s.Id}] 状態: {s.Status}『{s.Title}』完了条件: {string.Join(" / ", s.CompletionCriteria)}"))}
            - 直近のサイクル報告（サイクル #{report.CycleNumber}）:
              - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
              - 結果: {report.Outcome}／方向確認: {DirectionText.Label(report.DirectionCheck)}
              - 完了内容: {report.CompletedSummary}
              - 方向確認メモ: {report.DirectionCheck?.Notes ?? "（なし）"}
              - 証拠（成果物の所在）:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"    - {e}")))}
            """;
        // プランナーの継続セッションで評価する。エラー時の扱いは
        // ロードマップ生成と同じ（履歴を保存せずに止める。解釈失敗だけ単発再試行）。
        string text;
        TokenUsage usage;
        RoadmapEvaluationDto? dto;
        try
        {
            (text, usage) = await RunPlannerAsync(
                AgentCallKind.PlannerRoadmapEvaluation,
                "【依頼種別: ロードマップ評価】\n" + body,
                cancellationToken, includeKnowledge: true);
            dto = TryParseRoadmapEvaluation(text);
            if (dto is null)
            {
                _observer.OnDiagnosticLog("プランナーのロードマップ評価応答を解釈できなかったため、この回は単発セッションで再試行します。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog($"プランナーの実行でエラーのため、ロードマップ評価を止めます: {ex.Message}");
            throw;
        }
        if (dto is null)
        {
            (text, usage) = await _oneShot.RunOnceAsync(
                AgentCallKind.PlannerRoadmapEvaluationOneShot, PlannerPrompts.RoadmapEvaluationInstructions,
                KnowledgeDistributor.WithKnowledge(body, _distributor.KnowledgeSectionFor(KnowledgeRole.Planner)),
                cancellationToken, _settings.ResolvedReasoningEffortPlanner);
            dto = TryParseRoadmapEvaluation(text)
                ?? throw new InvalidOperationException(
                    $"ロードマップ評価の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
        }
        var validStepIds = roadmap.Steps.Select(s => s.Id).ToHashSet();
        var evaluations = dto.Steps
            .Where(e => validStepIds.Contains(e.StepId)
                        && Enum.TryParse<RoadmapStepStatus>(e.Status, ignoreCase: true, out _))
            .Select(e => new RoadmapStepEvaluation(
                e.StepId,
                Enum.Parse<RoadmapStepStatus>(e.Status, ignoreCase: true),
                e.Rationale))
            .ToList();
        return new RoadmapEvaluationResult(
            evaluations, dto.GoalAchieved, dto.Notes, usage,
            string.IsNullOrWhiteSpace(dto.RevisionNote) ? null : dto.RevisionNote,
            string.IsNullOrWhiteSpace(dto.Handover) ? null : dto.Handover.Trim());
    }

    public async Task<ProposalsResult> ProposeShortTermGoalsAsync(
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerProposal.BeginTimingScope();
        var backlog = _framework.Backlog
            .Where(i => i.Status == BacklogItemStatus.Pending)
            .OrderBy(i => i.Priority)
            .Select(i => $"- {i.Title}")
            .ToList();
        var skills = SkillLoader.Scan(_settings.ResolvedSkillsRoot);
        // ゴールの実現可能性（Issue #27、#30 で再定義）: ゴールを立てるプランナーへ、
        // ワーカーに実際に渡る道具（スキルごとのCLIツールの使用可否まで）を見せる。
        // 道具では実現できないゴールを立てさせないための前提情報。
        var skillCatalog = BuildWorkerToolCatalog(skills);
        // ロードマップがある場合は、その現在地を渡して候補を現在のステップへ寄せる
        var roadmap = _framework.Roadmap;
        var roadmapSection = roadmap is null
            ? "（ロードマップなし）"
            : string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"- ステップ{s.Order} [{s.Status}]『{s.Title}』（id: {s.Id}／完了条件: {string.Join(" / ", s.CompletionCriteria)}）")) +
              $"\n現在のステップはステップ{roadmap.CurrentStep?.Order}『{roadmap.CurrentStep?.Title}』です。";
        var lastReport = _framework.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        var lastCycleSection = lastReport is null
            ? "（まだサイクルなし）"
            : $"サイクル #{lastReport.CycleNumber}: 短期ゴール『{lastReport.ShortTermGoalTitle}』" +
              $"（結果: {lastReport.Outcome}／方向確認: {DirectionText.Label(lastReport.DirectionCheck)}）";
        // 上司役の指示（窓口チャット経由で状態に記録されたもの）は提案の判断材料にする
        var supervisorInstructionsSection = _framework.SupervisorInstructions.Count == 0
            ? "（なし）"
            : string.Join("\n", _framework.SupervisorInstructions.TakeLast(5).Select(i =>
                $"- {i.Text}（{i.RecordedAt:yyyy/MM/dd HH:mm}）"));
        var body = $"""
            現在の状態:
            - 長期ゴール: 『{_framework.Goal.Title}』（v{_framework.Goal.Version}）
            - 長期ゴールの説明: {_framework.Goal.Description}
            {MafPromptSections.PurposeSection(_settings, _framework)}
            - 完了サイクル数: {_framework.CycleCount}
            {_settings.ResolvedWorkFolders.PromptLine()}
            - ロードマップ:
            {roadmapSection}
            - 直近のサイクル:
            {lastCycleSection}
            - バックログ（未着手）:
            {(backlog.Count == 0 ? "（なし）" : string.Join("\n", backlog))}
            - 教訓メモ:
            {(_framework.Lessons.Count == 0 ? "（なし）" : string.Join("\n", _framework.Lessons.Select(l => $"- {l}")))}
            {MafPromptSections.FrameworkNotesSection(_framework)}
            - 上司役からの指示（直近。提案ではこれを優先すること）:
            {supervisorInstructionsSection}
            - ワーカーに渡る道具（スキルとツール。ゴールはこの道具で実現できる形で立てること）:
            {skillCatalog}

            現在のステップの完了に向けて、短期ゴール候補を提案してください
            （過去の結果と成果物を見て残作業から逆算すること。必要なら file_read で
            実物を確認）。ロードマップの見直しが必要な場合は roadmapRevision に
            改訂案を含めてください（不要なら null）。
            """;
        // プランナーの継続セッションで提案する。エラー時の扱いは
        // ロードマップ生成と同じ（履歴を保存せずに止める。解釈失敗だけ単発再試行）。
        try
        {
            var (plannerText, plannerUsage) = await RunPlannerAsync(
                AgentCallKind.PlannerProposal,
                "【依頼種別: 短期ゴール提案】\n" + body,
                cancellationToken, includeKnowledge: true);
            if (TryParseProposals(plannerText) is { } parsed)
            {
                return new ProposalsResult(
                    parsed.Proposals, plannerUsage,
                    parsed.LongTermGoalChangeProposal,
                    parsed.ProposedGoalTitle,
                    parsed.ProposedGoalDescription,
                    parsed.RoadmapRevision);
            }
            _observer.OnDiagnosticLog("プランナーの提案応答を解釈できなかったため、この回は単発セッションで再試行します。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog($"プランナーの実行でエラーのため、短期ゴール提案を止めます: {ex.Message}");
            throw;
        }
        var (text, usage) = await _oneShot.RunOnceAsync(
            AgentCallKind.PlannerProposalOneShot, PlannerPrompts.ProposeInstructions,
            KnowledgeDistributor.WithKnowledge(body, _distributor.KnowledgeSectionFor(KnowledgeRole.Planner)),
            cancellationToken, _settings.ResolvedReasoningEffortPlanner);
        var parsedProposals = TryParseProposals(text)
            ?? throw new InvalidOperationException(
                $"短期ゴール候補の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
        return new ProposalsResult(
            parsedProposals.Proposals, usage,
            parsedProposals.LongTermGoalChangeProposal,
            parsedProposals.ProposedGoalTitle,
            parsedProposals.ProposedGoalDescription,
            parsedProposals.RoadmapRevision);
    }

    /// <summary>
    /// 提案応答の解釈結果。usage は含まない
    /// （ProposalsResult への組み立ては呼び出し側が行う）。
    /// </summary>
    private sealed record ParsedProposals(
        IReadOnlyList<ShortTermGoalProposal> Proposals,
        string? LongTermGoalChangeProposal = null,
        string? ProposedGoalTitle = null,
        string? ProposedGoalDescription = null,
        RoadmapRevisionProposal? RoadmapRevision = null);

    /// <summary>
    /// 提案応答をパースする。新形式（オブジェクト: proposals＋roadmapRevision 等）と
    /// 旧形式（候補のJSON配列）の両方を受ける。解釈できなければ null。
    /// </summary>
    private static ParsedProposals? TryParseProposals(string text)
    {
        var obj = MafJson.Parse<ProposalsDto>(text);
        if (obj?.Proposals is not null && !obj.Proposals.Any(p => p is null)
            && obj.RoadmapRevision?.Revisions.Any(InvalidRevision) != true)
        {
            var proposals = obj.Proposals.Select(ToProposal).ToList();
            return new ParsedProposals(
                proposals,
                string.IsNullOrWhiteSpace(obj.LongTermGoalChangeProposal)
                    ? null : obj.LongTermGoalChangeProposal,
                obj.ProposedGoalTitle,
                obj.ProposedGoalDescription,
                ToRevisionProposal(obj.RoadmapRevision));
        }
        var arr = MafJson.Parse<List<ProposalDto>>(text);
        if (arr is not null && !arr.Any(p => p is null))
        {
            return new ParsedProposals(arr.Select(ToProposal).ToList());
        }
        return null;
    }

    private static bool InvalidRevision(RoadmapStepRevisionDto? revision) =>
        revision is null
        || revision.CompletionCriteria?.Any(c => c is null) == true
        || revision.StepOrder?.Any(id => id is null) == true
        || revision.NewSteps?.Any(InvalidStep) == true;

    private static bool InvalidStep(RoadmapStepDto? step) =>
        step is null || step.CompletionCriteria.Any(c => c is null);

    private static RoadmapDto? TryParseRoadmap(string text)
    {
        var dto = MafJson.Parse<RoadmapDto>(text);
        return dto is null || dto.Steps.Any(InvalidStep)
            || dto.GoalCompletionCriteria.Any(c => c is null) ? null : dto;
    }

    private static RoadmapEvaluationDto? TryParseRoadmapEvaluation(string text)
    {
        var dto = MafJson.Parse<RoadmapEvaluationDto>(text);
        return dto is null || dto.Steps.Any(step => step is null) ? null : dto;
    }

    private static ShortTermGoalProposal ToProposal(ProposalDto d) => new(
        d.Title, d.Rationale, d.ExpectedArtifact, d.BudgetSteps, d.SkillName,
        d.RoadmapStepId);

    /// <summary>
    /// 改訂案DTOをドメイン型へ変換する。kind が解釈できない変更は、自律適用の対象に
    /// ならない種別（ChangeGoalCriteria）へ倒し、エンジン側で確認待ちフローへ回させる。
    /// </summary>
    private static RoadmapRevisionProposal? ToRevisionProposal(RoadmapRevisionDto? dto)
    {
        if (dto is null || dto.Revisions.Count == 0)
        {
            return null;
        }
        var revisions = dto.Revisions.Select(r => new RoadmapStepRevision(
            Enum.TryParse<RoadmapRevisionKind>(r.Kind, ignoreCase: true, out var kind)
                ? kind
                : RoadmapRevisionKind.ChangeGoalCriteria,
            r.StepId,
            r.CompletionCriteria,
            r.NewSteps?.Select(s => new RoadmapStepDraft(
                s.Title,
                s.CompletionCriteria.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList()
            )).ToList(),
            r.StepOrder)).ToList();
        return new RoadmapRevisionProposal(dto.Reason, revisions);
    }

    public async Task<TokenUsage> ReportCycleResultAsync(
        CycleReport report, CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerCycleReport.BeginTimingScope();
        // サイクル結果をプランナーへ「報告」として投入し、文脈に蓄積させる。
        // 次の提案・評価はこの報告と、必要に応じて file_read で確認した成果物を踏まえて行われる。
        // 投入に失敗してもサイクルは止めない（状態プロンプト側で事実は次回も渡る）。
        var driftNote = report.DirectionCheck is { OnTrack: false } drift
            ? $"\n            - 方向確認の逸脱: {DirectionText.SeverityLabel(drift.Severity)} - {drift.DriftReason}" +
              "（次の短期ゴールや指示で軌道修正してください。検証者の指摘をそのまま作業指示にしないこと）"
            : string.Empty;
        var prompt = $"""
            【報告: サイクル #{report.CycleNumber} の結果】
            - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
            - 結果: {report.Outcome}／方向確認: {DirectionText.Label(report.DirectionCheck)}
            - 完了内容: {report.CompletedSummary}
            - 証拠（成果物の所在）:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"  - {e}")))}
            - 方向確認メモ: {report.DirectionCheck?.Notes ?? "（なし）"}{driftNote}
            - ステップ評価の要約: {report.RoadmapNote ?? "（評価なし）"}
            {(report.EscalationReason is not null ? $"- 確認事項: {report.EscalationReason}" : string.Empty)}
            この報告は記録のみです。成果物の実物確認が必要なら file_read を使ってください。
            返答は短い受領のみで構いません。
            """;
        try
        {
            var (_, usage) = await RunPlannerAsync(AgentCallKind.PlannerCycleReport, prompt, cancellationToken);
            return usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog(
                $"サイクル結果のプランナーへの報告に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    public async Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerSupervisorInstruction.BeginTimingScope();
        // 上司役の指示をプランナーへ投入し、以後の提案・評価の文脈に蓄積させる
        // （サイクル結果報告と同じ流儀）。指示の正本は状態ストア側にあり、
        // 投入に失敗してもサイクルやチャットは止めない。
        var prompt = $"""
            【上司指示】
            上司役から次の指示がありました。今後の提案・評価ではこの指示を優先してください。
            - 指示: {instruction.Text}
            - 受け取り経路: {instruction.Source}（{instruction.RecordedAt:yyyy/MM/dd HH:mm}）
            この伝達は記録のみです。返答は短い受領のみで構いません。
            """;
        try
        {
            var (_, usage) = await RunPlannerAsync(
                AgentCallKind.PlannerSupervisorInstruction, prompt, cancellationToken);
            return usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog(
                $"上司指示のプランナーへの投入に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    /// <summary>
    /// ワーカーの実現可能性の申告について、プランナーが判断する
    /// （Issue #27、#30 で再定義）。提案と同じプランナー継続セッションで判断する
    /// （ゴールを立てた文脈と道具の一覧を踏まえられる）。エラーが出たら
    /// 単発で無理に続けず、履歴を保存せずに例外を上へ返す（Issue #53 続き）。
    /// 応答を解釈できない場合だけ単発で再試行し、それでも解釈できなければ
    /// 安全側（申告を退ける）に倒す。
    /// </summary>
    public async Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.PlannerFeasibility.BeginTimingScope();
        var skills = SkillLoader.Scan(_settings.ResolvedSkillsRoot);
        var body = $"""
            短期ゴールの実行冒頭に、実行担当から「与えられたツールではゴール自体を
            実現できない」という申告がありました。作業はまだ始まっていません。
            申告を鵜呑みにせず、次のいずれかを判断してください。
            - revise_goal: ゴールが本当に道具で実現できない場合。目的とステップの
              完了条件は緩めず、道具で実現できる期待成果物（と必要なら狙い）へ修正する
            - change_skill: 別のスキル（使えるCLIツール）に替えれば実現できる場合
            - reject: 作業の工夫で実現できる、または申告の根拠が弱い場合。そのまま実行させる
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_settings, _framework)}
            - 短期ゴール: {goal.Title}（狙い: {goal.Rationale}／期待する成果物: {goal.ExpectedArtifact}）
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}
            - 実行担当の申告:
            {string.Join("\n", declarations.Select(d => $"- 「{d.Criterion}」: {d.Reason}"))}
            - ワーカーに渡る道具（スキルとツール）:
            {BuildWorkerToolCatalog(skills)}
            共有ナレッジ（手続きの知恵・共通教訓）に書かれたツールの制約も判断材料にしてください。
            """;
        try
        {
            var (plannerText, plannerUsage) = await RunPlannerAsync(
                AgentCallKind.PlannerFeasibility,
                "【依頼種別: ゴールの実現可能性判断】\n" + body,
                cancellationToken, includeKnowledge: true);
            if (TryParseFeasibilityJudgment(plannerText) is { } parsed)
            {
                return new GoalFeasibilityJudgment(
                    parsed.Decision, parsed.Reason, plannerUsage,
                    parsed.RevisedExpectedArtifact,
                    parsed.RevisedRationale,
                    parsed.NewSkillName);
            }
            _observer.OnDiagnosticLog("プランナーの実現可能性判断の応答を解釈できなかったため、この回は単発セッションで再試行します。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _observer.OnDiagnosticLog(
                $"プランナーの実行でエラーのため、実現可能性の判断を止めます: {ex.Message}");
            throw;
        }
        var (text, usage) = await _oneShot.RunOnceAsync(
            AgentCallKind.PlannerFeasibilityOneShot, PlannerPrompts.FeasibilityInstructions,
            KnowledgeDistributor.WithKnowledge(body, _distributor.KnowledgeSectionFor(KnowledgeRole.Planner)),
            cancellationToken, _settings.ResolvedReasoningEffortPlanner);
        var parsedJudgment = TryParseFeasibilityJudgment(text);
        return parsedJudgment is null
            ? new GoalFeasibilityJudgment(
                CriteriaFeasibilityDecision.Rejected,
                "実現可能性の判断応答を解釈できなかったため、安全側として申告を退けてそのまま実行させます。",
                usage)
            : new GoalFeasibilityJudgment(
                parsedJudgment.Decision, parsedJudgment.Reason, usage,
                parsedJudgment.RevisedExpectedArtifact,
                parsedJudgment.RevisedRationale,
                parsedJudgment.NewSkillName);
    }

    /// <summary>
    /// 実現可能性の判断応答の解釈結果。usage は含まない
    /// （GoalFeasibilityJudgment への組み立ては呼び出し側が行う）。
    /// </summary>
    private sealed record ParsedFeasibilityJudgment(
        CriteriaFeasibilityDecision Decision,
        string Reason,
        string? RevisedExpectedArtifact = null,
        string? RevisedRationale = null,
        string? NewSkillName = null);

    /// <summary>実現可能性の判断応答をパースする。解釈できなければ null。</summary>
    private static ParsedFeasibilityJudgment? TryParseFeasibilityJudgment(string text)
    {
        var dto = MafJson.Parse<FeasibilityJudgmentDto>(text);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Decision))
        {
            return null;
        }
        var decision = dto.Decision.Trim().ToLowerInvariant() switch
        {
            "revise_goal" or "revisedgoal" or "revise_criteria" or "revisedcriteria" or "revise" =>
                CriteriaFeasibilityDecision.RevisedCriteria,
            "change_skill" or "changedskill" or "change" =>
                CriteriaFeasibilityDecision.ChangedSkill,
            "reject" or "rejected" => CriteriaFeasibilityDecision.Rejected,
            _ => (CriteriaFeasibilityDecision?)null,
        };
        if (decision is null)
        {
            return null;
        }
        return new ParsedFeasibilityJudgment(
            decision.Value,
            string.IsNullOrWhiteSpace(dto.Reason) ? "（理由の記載なし）" : dto.Reason.Trim(),
            string.IsNullOrWhiteSpace(dto.RevisedExpectedArtifact)
                ? null : dto.RevisedExpectedArtifact.Trim(),
            string.IsNullOrWhiteSpace(dto.RevisedRationale)
                ? null : dto.RevisedRationale.Trim(),
            string.IsNullOrWhiteSpace(dto.NewSkillName) ? null : dto.NewSkillName.Trim());
    }

    private sealed class ProposalDto
    {
        public string Title { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
        public string ExpectedArtifact { get; set; } = string.Empty;
        public int BudgetSteps { get; set; } = 20;
        public string? SkillName { get; set; }
        public string? RoadmapStepId { get; set; }
    }

    /// <summary>提案応答の新形式（オブジェクト）。候補とロードマップ改訂案を併せて受ける。</summary>
    private sealed class ProposalsDto
    {
        public List<ProposalDto>? Proposals { get; set; }
        public RoadmapRevisionDto? RoadmapRevision { get; set; }
        public string? LongTermGoalChangeProposal { get; set; }
        public string? ProposedGoalTitle { get; set; }
        public string? ProposedGoalDescription { get; set; }
    }

    private sealed class RoadmapRevisionDto
    {
        public string Reason { get; set; } = string.Empty;
        public List<RoadmapStepRevisionDto> Revisions { get; set; } = new();
    }

    private sealed class RoadmapStepRevisionDto
    {
        public string Kind { get; set; } = string.Empty;
        public string? StepId { get; set; }
        public List<string>? CompletionCriteria { get; set; }
        public List<RoadmapStepDto>? NewSteps { get; set; }
        public List<string>? StepOrder { get; set; }
    }

    private sealed class RoadmapDto
    {
        public List<string> GoalCompletionCriteria { get; set; } = new();
        public List<RoadmapStepDto> Steps { get; set; } = new();
    }

    private sealed class RoadmapStepDto
    {
        public string Title { get; set; } = string.Empty;
        public List<string> CompletionCriteria { get; set; } = new();
    }

    private sealed class RoadmapEvaluationDto
    {
        public List<RoadmapStepEvaluationDto> Steps { get; set; } = new();
        public bool GoalAchieved { get; set; }
        public string Notes { get; set; } = string.Empty;
        public string? RevisionNote { get; set; }
        /// <summary>窓口への申し送り（Issue #36）。旧形式の応答では null。</summary>
        public string? Handover { get; set; }
    }

    private sealed class RoadmapStepEvaluationDto
    {
        public string StepId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
    }

    private sealed class FeasibilityJudgmentDto
    {
        public string Decision { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string? RevisedExpectedArtifact { get; set; }
        public string? RevisedRationale { get; set; }
        public string? NewSkillName { get; set; }
    }
}
