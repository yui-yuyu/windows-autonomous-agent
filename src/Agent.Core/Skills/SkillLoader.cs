namespace Agent.Core.Skills;

/// <summary>
/// スキルのメタ情報。起動時はこの name + description のみを提示する（段階的開示）。
/// Tools は frontmatter の tools: で宣言された「このスキルが使えるツールid」の一覧
/// （file = ファイル基本ツール、その他は tools.json のCLIツールid）。未宣言なら空。
/// </summary>
public sealed record SkillMetadata(
    string Name,
    string Description,
    string DirectoryPath,
    string SkillFilePath,
    IReadOnlyList<string> Tools);

/// <summary>
/// SKILL.md の YAML frontmatter から name / description / tools だけを読む簡易ローダ。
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

    /// <summary>frontmatter（--- で囲まれた範囲）の name / description / tools のみを抽出する。</summary>
    public static SkillMetadata? ParseFrontmatter(string skillFile, string directoryPath)
    {
        string? name = null;
        string? description = null;
        var tools = new List<string>();
        var inFrontmatter = false;
        var inToolsBlock = false;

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

            var trimmed = line.Trim();
            if (inToolsBlock && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                // tools: のブロック形式（- file のような行の並び）
                var item = trimmed[2..].Trim().Trim('"', '\'');
                if (item.Length > 0)
                {
                    tools.Add(item);
                }
                continue;
            }
            inToolsBlock = false;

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
            else if (key.Equals("tools", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length == 0)
                {
                    inToolsBlock = true; // 続く行がブロック形式のリスト
                }
                else
                {
                    // tools: [file, xleak] の flow 形式、または tools: file, xleak のカンマ区切り
                    var inner = value.Trim('[', ']');
                    foreach (var item in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var tool = item.Trim().Trim('"', '\'');
                        if (tool.Length > 0)
                        {
                            tools.Add(tool);
                        }
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        return new SkillMetadata(name, description ?? string.Empty, directoryPath, skillFile, tools);
    }

    /// <summary>スキルが適合した後にファイル全体を読む（段階的開示の2段目）。</summary>
    public static Task<string> LoadBodyAsync(SkillMetadata skill, CancellationToken cancellationToken = default) =>
        File.ReadAllTextAsync(skill.SkillFilePath, cancellationToken);

    /// <summary>
    /// スキルが適合した後に、frontmatter を除いた本文だけを読む。
    /// 実行セッションの指示へ埋め込むのはこちらを使う。
    /// </summary>
    public static async Task<string> LoadBodyOnlyAsync(
        SkillMetadata skill, CancellationToken cancellationToken = default) =>
        ExtractBody(await File.ReadAllTextAsync(skill.SkillFilePath, cancellationToken));

    /// <summary>SKILL.md 全文から frontmatter を取り除き、本文だけを返す。</summary>
    public static string ExtractBody(string fullText)
    {
        var lines = fullText.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return fullText.Trim();
        }
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                return string.Join("\n", lines.Skip(i + 1)).Trim();
            }
        }
        return fullText.Trim(); // frontmatter が閉じていない場合は全文を返す
    }
}
