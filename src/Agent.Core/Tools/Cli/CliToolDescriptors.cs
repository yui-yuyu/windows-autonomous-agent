using System.Text.RegularExpressions;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

internal static class CliToolDescriptors
{
    public const string FileToolId = "file";

    public static IReadOnlyList<KnowledgeRole> AllowedRoles { get; } = [KnowledgeRole.Worker];

    public static IEnumerable<ToolDescriptor> Create(
        IReadOnlyList<string> acceptedIds, ToolSetup? toolSetup)
    {
        if (toolSetup is null)
        {
            yield break;
        }
        foreach (var id in acceptedIds)
        {
            var def = toolSetup.Registry.GetRequired(id);
            var functionName = $"tool_{SanitizeFunctionName(def.Id)}";
            yield return new ToolDescriptor(functionName, ToolCatalogBuilder.DescribeCliFunction(def), AllowedRoles,
                [], c => new CliToolFunction(toolSetup.CreateRunner(c.Files!.WorkRoot),
                    def.Id, c.Recorder, functionName).RunAsync);
        }
    }

    /// <summary>関数名に使える文字（英数字・_・-）以外を _ に置換する。</summary>
    private static string SanitizeFunctionName(string id) =>
        Regex.Replace(id, "[^A-Za-z0-9_-]", "_");
}
