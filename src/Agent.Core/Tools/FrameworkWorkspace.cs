using Agent.Core.Models;

namespace Agent.Core.Tools;

/// <summary>
/// 枠組み専用の作業フォルダ（Issue #35）。
/// 作業ルート配下の <c>frameworks/&lt;id先頭8&gt;-&lt;タイトル&gt;</c> に枠組みごとの
/// フォルダを作り、中間ファイルと成果物の置き場所を分ける。派生枠組みは
/// 派生元のフォルダを読み取り専用で見れる。他の枠組みのフォルダへは
/// アクセスできない（ファイルツール側で遮断する）。
/// </summary>
public static class FrameworkWorkspace
{
    /// <summary>枠組みフォルダを置く作業ルート配下の親フォルダ名。</summary>
    public const string FrameworksDirectoryName = "frameworks";

    /// <summary>
    /// 枠組みに作業フォルダ名を割り当てて返す（既にあればそれを使う）。
    /// フォルダ名は状態に保存され、タイトルが変わっても安定する。
    /// </summary>
    public static string EnsureFolderName(GoalFramework framework)
    {
        if (!string.IsNullOrWhiteSpace(framework.WorkFolderName))
        {
            return framework.WorkFolderName;
        }
        var slug = Slugify(framework.Goal.Title);
        var shortId = framework.Id.Length >= 8 ? framework.Id[..8] : framework.Id;
        framework.WorkFolderName = slug.Length > 0
            ? $"{FrameworksDirectoryName}/{shortId}-{slug}"
            : $"{FrameworksDirectoryName}/{shortId}";
        return framework.WorkFolderName;
    }

    /// <summary>作業フォルダを実際に作る（既存枠組みは初回実行時にここで作られる）。</summary>
    public static string EnsureDirectory(string workRoot, GoalFramework framework)
    {
        var relative = EnsureFolderName(framework);
        Directory.CreateDirectory(Path.Combine(workRoot, relative));
        return relative;
    }

    /// <summary>
    /// この枠組みの範囲に絞ったファイルツールを作る。
    /// 自枠組みフォルダは読み書き、派生元フォルダと共有領域（作業ルート直下の
    /// 既存ファイル等）は読み取りのみ。他の枠組みのフォルダは遮断する。
    /// </summary>
    public static FileTools CreateScopedFileTools(string workRoot, GoalFramework framework)
    {
        var own = EnsureDirectory(workRoot, framework);
        var readOnly = string.IsNullOrWhiteSpace(framework.ParentWorkFolderName)
            ? Array.Empty<string>()
            : new[] { framework.ParentWorkFolderName };
        return new FileTools(workRoot, own, readOnly);
    }

    /// <summary>プロンプトへ入れる作業フォルダの説明行。</summary>
    public static string PromptLines(GoalFramework framework)
    {
        var own = EnsureFolderName(framework);
        var lines = $"- 専用の作業フォルダ: {own}（中間ファイル・作業ログ・成果物は" +
                    "このフォルダ配下に置くこと。ファイルツールのパスは作業ルートからの" +
                    "相対パスで指定する。共有領域の既存ファイルは読み取りのみ）";
        if (!string.IsNullOrWhiteSpace(framework.ParentWorkFolderName))
        {
            lines += $"\n- 派生元の作業フォルダ: {framework.ParentWorkFolderName}" +
                     "（読み取り専用。親の中間ファイル・成果物を活用し、" +
                     "同じ抽出・調査を繰り返さないこと。書き込みは自分のフォルダへ）";
        }
        return lines;
    }

    private static string Slugify(string title)
    {
        var chars = title.Trim()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--"))
        {
            slug = slug.Replace("--", "-");
        }
        return slug.Length <= 24 ? slug : slug[..24].TrimEnd('-');
    }
}
