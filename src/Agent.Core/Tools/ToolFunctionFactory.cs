using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

internal static class ToolFunctionFactory
{
    public static AIFunction Create(ToolDescriptor descriptor, ToolExecutionContext context)
    {
        var function = descriptor.Bind(context);
        return AIFunctionFactory.Create(function.Method, function.Target, new AIFunctionFactoryOptions
        {
            Name = descriptor.Id,
            Description = descriptor.Overrides?.GetValueOrDefault(context.Role) ?? descriptor.Description,
        });
    }
}
