using Agent.Core.Knowledge;
using Agent.Core.Skills;

namespace Agent.Core.Tools;

/// <summary>実行用の関数を生成せずに、ワーカーの既定ツールとスキル別のCLIを説明する。</summary>
internal static class ToolCatalogBuilder
{
    public static string BuildWorkerCatalog(IReadOnlyList<SkillMetadata> skills, ToolSetup? setup)
    {
        var lines = new List<string>();
        AddDefaults("ファイル基本ツール（スキル有無にかかわらず常時）", StaticToolRegistry.Files,
            "。対象は共有領域（作業ルート、読み取りのみ）と枠組み専用フォルダ（読み書き）で、" +
            "バイナリ形式（Excel/PDF等）の中身は直接読めない");
        AddDefaults("枠組みメモツール（常時）", StaticToolRegistry.Framework);
        AddDefaults("共有ナレッジツール（常時）", StaticToolRegistry.Knowledge);
        lines.Add("- スキルを指定しないゴール: 既定ツールのみ（CLIツールは使えない）");

        void AddDefaults(string label, IEnumerable<ToolDescriptor> group, string suffix = "")
        {
            var tools = group.Where(tool => tool.IsDefaultFor(KnowledgeRole.Worker))
                .Select(tool => $"{tool.Id}（{tool.CatalogSummary ?? tool.DescriptionFor(KnowledgeRole.Worker)}）")
                .ToList();
            if (tools.Count > 0)
            {
                lines.Add($"- {label}: {string.Join("／", tools)}{suffix}");
            }
        }

        if (skills.Count == 0)
        {
            lines.Add("- 利用可能なスキル: （なし）");
            return string.Join("\n", lines);
        }
        foreach (var skill in skills)
        {
            var cliTools = skill.Tools
                .Where(id => !id.Equals(CliToolDescriptors.FileToolId, StringComparison.OrdinalIgnoreCase))
                .Select(id => DescribeCliToolAvailability(id, setup))
                .ToList();
            lines.Add($"- スキル {skill.Name}: {skill.Description}" +
                      $"（使えるCLIツール: {(cliTools.Count == 0 ? "なし（既定ツールのみ）" : string.Join("、", cliTools))}）");
        }
        return string.Join("\n", lines);
    }

    /// <summary>CLIツール1件の説明と使用可否（検証結果つき）を1行にする。</summary>
    private static string DescribeCliToolAvailability(string toolId, ToolSetup? setup)
    {
        if (setup is null || !setup.Registry.TryGet(toolId, out var def))
        {
            return $"{toolId}（台帳に未登録のため使用不可）";
        }
        // tools.json の説明には配置方法などの運用メモも含まれるため、
        // プランナーへは先頭部分だけを渡す（実現可能性の判断には用途が分かれば足りる）
        var description = string.IsNullOrWhiteSpace(def.Description)
            ? def.DisplayName
            : Truncate(def.Description.ReplaceLineEndings(" "));

        static string Truncate(string text) =>
            text.Length <= 200 ? text : text[..200] + "…";

        if (setup.IsUsable(toolId))
        {
            return $"{toolId}（{description}／使用可）";
        }
        var status = setup.GetStatus(toolId);
        return $"{toolId}（{description}／検証NGのため使用不可: {status.Status}）";
    }

    public static string DescribeCliFunction(ToolDefinition def)
    {
        var description = string.IsNullOrWhiteSpace(def.Description)
            ? $"CLIツール '{def.DisplayName}' を実行する。"
            : def.Description;
        if (def.AllowedArguments.Count > 0)
        {
            description += $" 第1引数は次のいずれか: {string.Join(", ", def.AllowedArguments)}。";
        }
        return description;
    }
}
