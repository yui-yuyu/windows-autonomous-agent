using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class ToolAttribute(string id, string description, params KnowledgeRole[] allowedRoles) : Attribute
{
    public string Id { get; } = id;
    public string Description { get; } = description;
    public KnowledgeRole[] AllowedRoles { get; } = allowedRoles;
    // 現行の静的ツールは許可された役割すべてに常設する。
    public KnowledgeRole[] DefaultRoles { get; set; } = allowedRoles;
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
    IReadOnlyDictionary<KnowledgeRole, string>? Overrides = null);
