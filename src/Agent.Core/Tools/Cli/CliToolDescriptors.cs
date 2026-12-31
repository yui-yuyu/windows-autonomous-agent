using System.Text.RegularExpressions;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

internal static class CliToolDescriptors
{
    public const string FileToolId = "file";

    public static IEnumerable<ToolDescriptor> Create(
        IReadOnlyCollection<string> allowedToolIds, ToolSetup? toolSetup,
        ICollection<string> notes, ICollection<string> includedCliToolIds)
    {
        var allowed = new HashSet<string>(allowedToolIds, StringComparer.OrdinalIgnoreCase);

        foreach (var id in allowed.Where(id => !id.Equals(FileToolId, StringComparison.OrdinalIgnoreCase)))
        {
            if (toolSetup is null || !toolSetup.Registry.TryGet(id, out var def))
            {
                notes.Add($"ツール '{id}' は台帳に登録されていないため使用できません。");
                continue;
            }
            if (!toolSetup.IsUsable(id))
            {
                var status = toolSetup.GetStatus(id);
                notes.Add($"ツール '{id}' は検証NG（{status.Status}: {status.Detail}）のため使用できません。このツールが必要な形式はスキップ扱いにしてください。");
                continue;
            }
            var functionName = $"tool_{SanitizeFunctionName(def.Id)}";
            var description = string.IsNullOrWhiteSpace(def.Description)
                ? $"CLIツール '{def.DisplayName}' を実行する。"
                : def.Description;
            if (def.AllowedArguments.Count > 0)
            {
                description += $" 第1引数は次のいずれか: {string.Join(", ", def.AllowedArguments)}。";
            }
            yield return new ToolDescriptor(functionName, description, [KnowledgeRole.Worker],
                [], c => new CliToolFunction(toolSetup.CreateRunner(c.Files!.WorkRoot),
                    def.Id, c.Recorder, functionName).RunAsync);
            includedCliToolIds.Add(def.Id);
        }
    }

    /// <summary>関数名に使える文字（英数字・_・-）以外を _ に置換する。</summary>
    private static string SanitizeFunctionName(string id) =>
        Regex.Replace(id, "[^A-Za-z0-9_-]", "_");
}
