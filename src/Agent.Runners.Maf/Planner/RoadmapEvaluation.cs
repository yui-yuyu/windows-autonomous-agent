using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Planner;

internal sealed class RoadmapEvaluation(
    AgentSettings _settings, GoalFramework _framework, PlannerOneShotFallback fallback)
{
    internal async Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        CycleReport report, CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerRoadmapEvaluation);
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
        var operation = new PlannerOperation<RoadmapEvaluationDto>(
            AgentCallKind.PlannerRoadmapEvaluation, AgentCallKind.PlannerRoadmapEvaluationOneShot,
            "【依頼種別: ロードマップ評価】\n" + body,
            PlannerPrompts.RoadmapEvaluationInstructions, body,
            TryParseRoadmapEvaluation,
            "プランナーのロードマップ評価応答を解釈できなかったため、この回は単発セッションで再試行します。",
            ex => $"プランナーの実行でエラーのため、ロードマップ評価を止めます: {ex.Message}",
            text => throw new InvalidOperationException(
                $"ロードマップ評価の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}"));
        var (dto, usage) = await fallback.RunAsync(operation, cancellationToken);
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

    private static RoadmapEvaluationDto? TryParseRoadmapEvaluation(string text)
    {
        var dto = MafJson.Parse<RoadmapEvaluationDto>(text);
        return dto is null || dto.Steps.Any(step => step is null) ? null : dto;
    }

    private sealed class RoadmapEvaluationDto
    {
        public List<RoadmapStepEvaluationDto> Steps { get; set; } = new();
        public bool GoalAchieved { get; set; }
        public string Notes { get; set; } = string.Empty;
        public string? RevisionNote { get; set; }
        /// <summary>窓口への申し送り（Issue #36）。</summary>
        public string? Handover { get; set; }
    }

    private sealed class RoadmapStepEvaluationDto
    {
        public string StepId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
    }
}
