using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Skills;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Worker;

internal sealed record WorkerToolSelection(
    SkillMetadata? Skill, IReadOnlyList<string> CliIds,
    IReadOnlyList<string> ToolNotes, ExecutionResult? Infeasibility)
{
    internal static WorkerToolSelection Resolve(ShortTermGoal goal, string skillsRoot, ToolSetup? setup)
    {
        var skill = string.IsNullOrWhiteSpace(goal.SkillName) ? null
            : SkillLoader.Scan(skillsRoot)
                .FirstOrDefault(s => s.Name.Equals(goal.SkillName, StringComparison.OrdinalIgnoreCase));
        var resolution = AdditionalToolResolver.Resolve(
            goal.ToolIds, skill?.Tools, KnowledgeRole.Worker, setup);
        var notes = resolution.Rejections.Values.ToList();
        if (goal.ToolIds is not null && notes.Count > 0)
        {
            const string summary = "計画指定の追加ツールが使用できないため、再計画を求めます（作業は未開始）。";
            notes.Insert(0, summary);
            var declaration = new CriteriaInfeasibilityDeclaration
            {
                Criterion = string.IsNullOrWhiteSpace(goal.ExpectedArtifact) ? "計画指定の追加ツール" : goal.ExpectedArtifact,
                Reason = string.Join(Environment.NewLine, notes),
            };
            return new(skill, [], notes, new ExecutionResult(
                false, summary, [], TokenUsage.Zero, Steps: [], GoalInfeasibility: [declaration]));
        }
        if (skill is null && !string.IsNullOrWhiteSpace(goal.SkillName))
        {
            notes.Add($"指定スキル '{goal.SkillName}' が見つかりませんでした。ファイルツールのみで実行します。");
        }
        return new(skill, resolution.AcceptedIds, notes, null);
    }
}
