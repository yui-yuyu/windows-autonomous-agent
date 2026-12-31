using Agent.Core.Models;

namespace Agent.Core.Tools;

internal static class GoalPurposeFactory
{
    internal static GoalPurpose Create(
        string? why, string? background, string? audience,
        string? successDefinition, string? nonGoals,
        bool? artifactFileRequired = null) => new()
    {
        Why = why?.Trim() ?? string.Empty,
        Background = background?.Trim() ?? string.Empty,
        Audience = audience?.Trim() ?? string.Empty,
        SuccessDefinition = successDefinition?.Trim() ?? string.Empty,
        NonGoals = string.IsNullOrWhiteSpace(nonGoals)
            ? new List<string>()
            : nonGoals.Split(new[] { '、', '／', '/', ';', '；' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList(),
        ArtifactFileRequired = artifactFileRequired,
    };
}
