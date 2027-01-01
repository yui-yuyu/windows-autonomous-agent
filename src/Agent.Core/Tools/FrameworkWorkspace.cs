using Agent.Core.Models;
using Agent.Core.Settings;

namespace Agent.Core.Tools;

/// <summary>
/// 枠組み専用の作業フォルダ（Issue #35、置き場所は Issue #39 で移行）。
/// sessions／logs／knowledge と同じ保存領域
/// （既定 %AppData%\WindowsAutonomousAgent\frameworks、AGENT_FRAMEWORKS_ROOT で
/// 変更可）の配下に枠組みごとのフォルダを作り、中間ファイルと成果物の
/// 置き場所を分ける。派生枠組みは派生元のフォルダを読み取り専用で見れる。
/// 他の枠組みのフォルダへはアクセスできない（ファイルツール側で遮断する）。
/// 作業ルート（AGENT_WORK_ROOT）は入力文書の共有領域として読み取りのまま。
///
/// 状態に保存するフォルダ名は親フォルダからの相対名（&lt;id先頭8&gt;-&lt;タイトル&gt;）
/// だけを持つ。
/// </summary>
public static class FrameworkWorkspace
{
    /// <summary>
    /// 枠組みに作業フォルダ名を割り当てて返す（既にあればそれを使う）。
    /// フォルダ名は状態に保存され、タイトルが変わっても安定する。
    /// </summary>
    public static string EnsureFolderName(GoalFramework framework)
    {
        var existing = NormalizeFolderName(framework.WorkFolderName);
        if (existing is not null)
        {
            framework.WorkFolderName = existing;
            return existing;
        }
        var slug = Slugify(framework.Goal.Title);
        var shortId = framework.Id.Length >= 8 ? framework.Id[..8] : framework.Id;
        framework.WorkFolderName = slug.Length > 0 ? $"{shortId}-{slug}" : shortId;
        return framework.WorkFolderName;
    }

    /// <summary>専用フォルダ名は単一の名前だけを受け付ける。</summary>
    private static string? NormalizeFolderName(string? folderName)
    {
        var name = folderName?.Trim();
        return string.IsNullOrEmpty(name) || name is "." or ".."
            || name.IndexOfAny(['/', '\\', ':']) >= 0 ? null : name;
    }

    /// <summary>枠組みフォルダの絶対パス（実体のある場所）。</summary>
    public static string FolderPath(string frameworksRoot, GoalFramework framework) =>
        Path.Combine(Path.GetFullPath(frameworksRoot), EnsureFolderName(framework));

    /// <summary>フォルダ名から絶対パスを解決する（派生元など名前だけ分かる場合）。</summary>
    public static string? FolderPathForName(string frameworksRoot, string? folderName)
    {
        var leaf = NormalizeFolderName(folderName);
        return leaf is null
            ? null
            : Path.Combine(Path.GetFullPath(frameworksRoot), leaf);
    }

    /// <summary>枠組み専用の作業フォルダを作る。</summary>
    public static string EnsureDirectory(string frameworksRoot, GoalFramework framework)
    {
        var folder = FolderPath(frameworksRoot, framework);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// この枠組みの範囲に絞ったファイルツールを作る。
    /// 自枠組みフォルダは読み書き、派生元フォルダと作業ルート（共有領域）は
    /// 読み取りのみ。他の枠組みのフォルダは遮断する。
    /// </summary>
    public static FileTools CreateScopedFileTools(
        string workRoot, string frameworksRoot, GoalFramework framework) =>
        CreateScopedFileTools(null, workRoot, frameworksRoot, framework);

    /// <summary>
    /// 対象フォルダ解決結果（folders.json）を反映したファイルツールを作る。
    /// folders.json が効いている場合は共有領域がその一覧になり、モードに
    /// 従って読み書きが決まる。効いていない場合は従来どおり。
    /// </summary>
    public static FileTools CreateScopedFileTools(
        WorkFoldersConfig? workFolders, string workRoot,
        string frameworksRoot, GoalFramework framework)
    {
        var own = EnsureDirectory(frameworksRoot, framework);
        var parent = FolderPathForName(frameworksRoot, framework.ParentWorkFolderName);
        return new FileTools(
            workRoot, frameworksRoot, own, parent,
            workFolders is { UseExplicitFolders: true } ? workFolders.Folders : null);
    }

    /// <summary>プロンプトへ入れる作業フォルダの説明行（パスは実体の絶対パス）。</summary>
    public static string PromptLines(
        string frameworksRoot, GoalFramework framework,
        WorkFoldersConfig? workFolders = null)
    {
        var own = FolderPath(frameworksRoot, framework);
        var lines = $"- 専用の作業フォルダ: {own}（中間ファイル・成果物は" +
                    "このフォルダ配下に置くこと。記録目的の作業ログ・中間メモは" +
                    "ファイルではなく framework_note_append で枠組みメモへ残すこと。" +
                    "ファイルツールではこの絶対パスで指定する）";
        if (workFolders is not null)
        {
            lines += "\n" + workFolders.PromptLine();
        }
        var parent = FolderPathForName(frameworksRoot, framework.ParentWorkFolderName);
        if (parent is not null)
        {
            lines += $"\n- 派生元の作業フォルダ: {parent}" +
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
