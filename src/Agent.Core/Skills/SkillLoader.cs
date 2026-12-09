namespace Agent.Core.Skills;

/// <summary>
/// スキルのメタ情報。起動時はこの name + description のみを提示する（段階的開示）。
/// </summary>
public sealed record SkillMetadata(
    string Name,
    string Description,
    string DirectoryPath,
    string SkillFilePath);

/// <summary>
/// SKILL.md の YAML frontmatter から name / description だけを読む簡易ローダ。
/// 本文は適合が決まるまで読まない（LoadBodyAsync が明示読み込み用）。
/// </summary>
public static class SkillLoader
{
    public static IReadOnlyList<SkillMetadata> Scan(string skillsRoot)
    {
        var results = new List<SkillMetadata>();
        if (!Directory.Exists(skillsRoot))
        {
            return results;
        }

        foreach (var dir in Directory.GetDirectories(skillsRoot))
        {
            var skillFile = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(skillFile))
            {
                continue;
            }

            var meta = ParseFrontmatter(skillFile, dir);
            if (meta is not null)
            {
                results.Add(meta);
            }
        }
        return results;
    }

    /// <summary>frontmatter（--- で囲まれた範囲）の name / description のみを抽出する。</summary>
    public static SkillMetadata? ParseFrontmatter(string skillFile, string directoryPath)
    {
        string? name = null;
        string? description = null;
        var inFrontmatter = false;

        foreach (var rawLine in File.ReadLines(skillFile))
        {
            var line = rawLine.TrimEnd();
            if (line.Trim() == "---")
            {
                if (!inFrontmatter)
                {
                    inFrontmatter = true;
                    continue;
                }
                break; // frontmatter 終了。本文は読まない
            }
            if (!inFrontmatter)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name = value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description = value;
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        return new SkillMetadata(name, description ?? string.Empty, directoryPath, skillFile);
    }

    /// <summary>スキルが適合した後に本文を読む（段階的開示の2段目）。</summary>
    public static Task<string> LoadBodyAsync(SkillMetadata skill, CancellationToken cancellationToken = default) =>
        File.ReadAllTextAsync(skill.SkillFilePath, cancellationToken);
}
