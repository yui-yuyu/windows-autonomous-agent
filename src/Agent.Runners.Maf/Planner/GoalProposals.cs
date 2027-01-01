using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Planner;

internal sealed class GoalProposals(
    AgentSettings _settings, GoalFramework _framework, ToolSetup? _toolSetup,
    PlannerOneShotFallback fallback)
{
    internal async Task<ProposalsResult> ProposeShortTermGoalsAsync(
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerProposal);
        var backlog = _framework.Backlog
            .Where(i => i.Status == BacklogItemStatus.Pending)
            .OrderBy(i => i.Priority)
            .Select(i => $"- {i.Title}")
            .ToList();
        var skills = SkillLoader.Scan(_settings.ResolvedSkillsRoot);
        // ゴールの実現可能性（Issue #27、#30 で再定義）: ゴールを立てるプランナーへ、
        // ワーカーに実際に渡る道具（スキルごとのCLIツールの使用可否まで）を見せる。
        // 道具では実現できないゴールを立てさせないための前提情報。
        var skillCatalog = ToolCatalogBuilder.BuildWorkerCatalog(skills, _toolSetup);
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
        var operation = new PlannerOperation<ParsedProposals>(
            AgentCallKind.PlannerProposal, AgentCallKind.PlannerProposalOneShot,
            "【依頼種別: 短期ゴール提案】\n" + body,
            PlannerPrompts.ProposeInstructions, body,
            text => TryParseProposals(text, skills, _toolSetup),
            "プランナーの提案応答を解釈できなかったため、この回は単発セッションで再試行します。",
            ex => $"プランナーの実行でエラーのため、短期ゴール提案を止めます: {ex.Message}",
            text => throw new InvalidOperationException(
                $"短期ゴール候補の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}"));
        var (parsedProposals, usage) = await fallback.RunAsync(operation, cancellationToken);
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
    /// 提案応答をパースする。解釈できなければ null。
    /// </summary>
    private static ParsedProposals? TryParseProposals(
        string text, IReadOnlyList<SkillMetadata> skills, ToolSetup? setup)
    {
        var obj = MafJson.Parse<ProposalsDto>(text);
        if (obj?.Proposals is not { } candidates || obj.RoadmapRevision?.Revisions.Any(InvalidRevision) == true)
        {
            return null;
        }
        var proposals = new List<ShortTermGoalProposal>();
        foreach (var d in candidates)
        {
            if (d is null || PlannerValidation.ValidateToolIds(d.SkillName, d.ToolIds, skills, setup) is not { } ids)
            {
                return null;
            }
            proposals.Add(new ShortTermGoalProposal(
                d.Title, d.Rationale, d.ExpectedArtifact, d.BudgetSteps, ids, d.SkillName,
                d.RoadmapStepId));
        }
        return new ParsedProposals(
            proposals,
            string.IsNullOrWhiteSpace(obj.LongTermGoalChangeProposal)
                ? null : obj.LongTermGoalChangeProposal,
            obj.ProposedGoalTitle,
            obj.ProposedGoalDescription,
            ToRevisionProposal(obj.RoadmapRevision));
    }

    private static bool InvalidRevision(RoadmapStepRevisionDto? revision) =>
        revision is null
        || revision.CompletionCriteria?.Any(c => c is null) == true
        || revision.StepOrder?.Any(id => id is null) == true
        || revision.NewSteps?.Any(PlannerValidation.InvalidStep) == true;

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

    private sealed class ProposalDto
    {
        public string Title { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
        public string ExpectedArtifact { get; set; } = string.Empty;
        public int BudgetSteps { get; set; } = 20;
        public string? SkillName { get; set; }
        public required List<string> ToolIds { get; set; }
        public string? RoadmapStepId { get; set; }
    }

    /// <summary>提案応答。候補とロードマップ改訂案を併せて受ける。</summary>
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
}
