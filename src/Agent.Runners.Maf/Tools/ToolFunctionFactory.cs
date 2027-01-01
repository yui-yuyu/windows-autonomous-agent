using Agent.Core.Tools;
using Microsoft.Extensions.AI;

namespace Agent.Runners.Maf.Tools;

internal static class ToolFunctionFactory
{
    public static AIFunction Create(ToolDescriptor descriptor, ToolExecutionContext context)
    {
        var function = descriptor.Bind(context);
        return AIFunctionFactory.Create(function.Method, function.Target, new AIFunctionFactoryOptions
        {
            Name = descriptor.Id,
            Description = descriptor.DescriptionFor(context.Role),
        });
    }
}
