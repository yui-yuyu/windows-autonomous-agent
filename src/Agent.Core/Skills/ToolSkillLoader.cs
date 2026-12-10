namespace Agent.Core.Skills;

/// <summary>
/// ツール基準スキル（skills/tools/＜ツールid＞/SKILL.md）のローダ。
/// 通常スキルとは別枠で、SkillLoader.Scan（skills ルート直下のみ走査）の
/// 対象外の場所に置くため、Propose のスキルカタログには混入しない。
/// Execute でそのCLIツールが実際にセッションへ渡された場合にだけ、
/// 呼び出し側が本文を指示へ追加する。
/// </summary>
public static class ToolSkillLoader
{
    /// <summary>
    /// ツールスキルのファイルパスを返す。無い場合と、ツールidに
    /// パス区切り等が含まれる場合は null（skills フォルダ外へ出ない）。
    /// </summary>
    public static string? GetSkillFilePath(string skillsRoot, string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)
            || toolId.Contains('/')
            || toolId.Contains('\\')
            || toolId.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }
        var path = Path.Combine(skillsRoot, "tools", toolId, "SKILL.md");
        return File.Exists(path) ? path : null;
    }

    /// <summary>ツールスキルの本文（frontmatter を除いた部分）を読む。無ければ null。</summary>
    public static async Task<string?> LoadBodyOnlyAsync(
        string skillsRoot, string toolId, CancellationToken cancellationToken = default)
    {
        var path = GetSkillFilePath(skillsRoot, toolId);
        if (path is null)
        {
            return null;
        }
        var body = SkillLoader.ExtractBody(await File.ReadAllTextAsync(path, cancellationToken));
        return body.Length == 0 ? null : body;
    }
}
