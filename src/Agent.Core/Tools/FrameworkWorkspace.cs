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
/// だけを持つ。旧形式（作業ルート配下 frameworks/&lt;名前&gt;）で保存された名前は
/// 読み込み時に親フォルダ部分を取り除いて解決し、旧場所に実体が残っていれば
/// 初回実行時に新しい置き場所へ移す。
/// </summary>
public static class FrameworkWorkspace
{
    /// <summary>旧形式の親フォルダ名（作業ルート配下。移行判定にだけ使う）。</summary>
    public const string LegacyFrameworksDirectoryName = "frameworks";

    /// <summary>
    /// 枠組みに作業フォルダ名を割り当てて返す（既にあればそれを使う）。
    /// フォルダ名は状態に保存され、タイトルが変わっても安定する。
    /// 旧形式（frameworks/&lt;名前&gt;）で保存されていた場合は名前だけに直す。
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

    /// <summary>
    /// 保存されたフォルダ名を現在の形式（親フォルダからの相対名）へ正規化する。
    /// 旧形式の frameworks/ 接頭辞や区切り文字の違いを吸収する。空なら null。
    /// </summary>
    public static string? NormalizeFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return null;
        }
        var name = folderName.Trim().Replace('\\', '/').Trim('/');
        if (name.StartsWith(
                LegacyFrameworksDirectoryName + "/", StringComparison.OrdinalIgnoreCase))
        {
            name = name[(LegacyFrameworksDirectoryName.Length + 1)..];
        }
        // フォルダ名は1階層だけ（パス区切りを含む保存値は末尾の要素を使う）
        var leaf = name.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(leaf) ? null : leaf;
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

    /// <summary>
    /// 作業フォルダを実際に作る（既存枠組みは初回実行時にここで作られる）。
    /// 旧場所（作業ルート配下 frameworks/&lt;名前&gt;）に実体が残っていれば、
    /// 新しい置き場所へ移す。移行に失敗しても作業は止めず、新しいフォルダで
    /// 続行する（旧場所のファイルは共有領域として読み取りでは拾える）。
    /// </summary>
    public static string EnsureDirectory(
        string frameworksRoot, string workRoot, GoalFramework framework)
    {
        var folder = FolderPath(frameworksRoot, framework);
        MigrateLegacyFolder(workRoot, EnsureFolderName(framework), folder);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>旧場所の枠組みフォルダを新しい置き場所へ移す（ベストエフォート）。</summary>
    private static void MigrateLegacyFolder(
        string workRoot, string leaf, string newFolder)
    {
        try
        {
            var legacy = Path.Combine(
                Path.GetFullPath(workRoot), LegacyFrameworksDirectoryName, leaf);
            if (!Directory.Exists(legacy)
                || string.Equals(
                    Path.GetFullPath(legacy), Path.GetFullPath(newFolder),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!Directory.Exists(newFolder))
            {
                Directory.CreateDirectory(
                    Path.GetDirectoryName(Path.GetFullPath(newFolder))!);
                Directory.Move(legacy, newFolder);
                return;
            }
            // 両方にある場合は、無いファイルだけを移す（上書きしない）
            foreach (var file in Directory.GetFiles(
                         legacy, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(legacy, file);
                var destination = Path.Combine(newFolder, relative);
                if (File.Exists(destination))
                {
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
            }
        }
        catch
        {
            // 移行失敗で作業を止めない。旧場所は共有領域の読み取りで拾える
        }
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
        var own = EnsureDirectory(frameworksRoot, workRoot, framework);
        var parent = FolderPathForName(frameworksRoot, framework.ParentWorkFolderName);
        if (parent is not null)
        {
            // 派生元も旧場所に残っていれば移しておく（読み取りで最新を見れるように）
            var parentLeaf = NormalizeFolderName(framework.ParentWorkFolderName)!;
            framework.ParentWorkFolderName = parentLeaf;
            MigrateLegacyFolder(workRoot, parentLeaf, parent);
        }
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
