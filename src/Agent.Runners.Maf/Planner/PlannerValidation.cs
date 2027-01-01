using Agent.Core.Knowledge;
using Agent.Core.Skills;
using Agent.Core.Tools;

namespace Agent.Runners.Maf.Planner;

internal sealed class RoadmapStepDto
{
    public string Title { get; set; } = string.Empty;
    public List<string> CompletionCriteria { get; set; } = new();
}

internal static class PlannerValidation
{
    internal static IReadOnlyList<string>? ValidateToolIds(
        string? skillName, IReadOnlyList<string> ids, IReadOnlyList<SkillMetadata> skills, ToolSetup? setup)
    {
        var skill = skills.FirstOrDefault(s => s.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase));
        var resolution = AdditionalToolResolver.Resolve(ids, skill?.Tools, KnowledgeRole.Worker, setup);
        return resolution.Rejections.Count == 0 ? resolution.AcceptedIds : null;
    }

    internal static bool InvalidStep(RoadmapStepDto? step) =>
        step is null || step.CompletionCriteria.Any(c => c is null);
}
