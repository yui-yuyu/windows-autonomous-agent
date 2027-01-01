using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Planner;

internal sealed class RoadmapCreation(
    AgentSettings _settings, GoalFramework _framework, PlannerOneShotFallback fallback)
{
    internal async Task<RoadmapCreationResult> CreateRoadmapAsync(
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerRoadmap);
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
        var operation = new PlannerOperation<RoadmapDto>(
            AgentCallKind.PlannerRoadmap, AgentCallKind.PlannerRoadmapOneShot,
            "【依頼種別: ロードマップ生成】\n" + body,
            PlannerPrompts.RoadmapInstructions, body,
            TryParseRoadmap,
            "プランナーのロードマップ生成応答を解釈できなかったため、この回は単発セッションで再試行します。",
            ex => $"プランナーの実行でエラーのため、ロードマップ生成を止めます: {ex.Message}",
            text => throw new InvalidOperationException(
                $"ロードマップの応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}"));
        var (dto, usage) = await fallback.RunAsync(operation, cancellationToken);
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

    private static RoadmapDto? TryParseRoadmap(string text)
    {
        var dto = MafJson.Parse<RoadmapDto>(text);
        return dto is null || dto.Steps.Any(PlannerValidation.InvalidStep)
            || dto.GoalCompletionCriteria.Any(c => c is null) ? null : dto;
    }

    private sealed class RoadmapDto
    {
        public List<string> GoalCompletionCriteria { get; set; } = new();
        public List<RoadmapStepDto> Steps { get; set; } = new();
    }
}
