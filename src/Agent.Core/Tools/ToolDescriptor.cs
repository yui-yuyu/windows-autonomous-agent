using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class ToolAttribute(string id, string description, params KnowledgeRole[] allowedRoles) : Attribute
{
    public string Id { get; } = id;
    public string Description { get; } = description;
    public KnowledgeRole[] AllowedRoles { get; } = allowedRoles;
    public string? CatalogSummary { get; set; }
    // 省略時は常設せず、明示的に選択された場合のみ公開する。
    public KnowledgeRole[] DefaultRoles { get; set; } = [];
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class ToolDescriptionAttribute(KnowledgeRole role, string description) : Attribute
{
    public KnowledgeRole Role { get; } = role;
    public string Description { get; } = description;
}

internal sealed record ToolDescriptor(
    string Id,
    string Description,
    IReadOnlyList<KnowledgeRole> AllowedRoles,
    IReadOnlyList<KnowledgeRole> DefaultRoles,
    Func<ToolExecutionContext, Delegate> Bind,
    IReadOnlyDictionary<KnowledgeRole, string>? Overrides = null,
    string? CatalogSummary = null)
{
    public bool IsDefaultFor(KnowledgeRole role) =>
        AllowedRoles.Contains(role) && DefaultRoles.Contains(role);

    public string DescriptionFor(KnowledgeRole role) =>
        Overrides?.GetValueOrDefault(role) ?? Description;
}
