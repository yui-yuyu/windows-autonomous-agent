using System.Text.RegularExpressions;

namespace Agent.Core.Tools;

/// <summary>
/// ファイル基本ツール（ネイティブ実装）。
/// 一覧／読み（行範囲の部分読み込み対応）／書き／正規表現置換を提供する。
/// 移動・削除は承認必須のため次段階で追加する。
///
/// アクセス範囲（Issue #35、置き場所は Issue #39）:
/// - 作業ルート（入力文書の共有領域）: 相対パスで指定し、読み取りのみ
/// - 自枠組みの専用フォルダ（frameworksRoot 配下）: 絶対パスで指定し、読み書き可
/// - 派生元の専用フォルダ: 絶対パスで指定し、読み取りのみ
/// 他の枠組みのフォルダと範囲外の絶対パスは遮断する。
/// 旧形式の論理パス frameworks/&lt;名前&gt;/... は、自・派生元分だけ新しい
/// 置き場所へ読み替える（過去の文脈やスキルが旧表記でも壊れないように）。
/// 共有領域への書き込み指定は自フォルダ配下へ振り替え、実際の保存先
/// （絶対パス）を返す。範囲指定なし（専用フォルダ未指定）の場合は従来どおり
/// 作業ルート配下の読み書きになる。
/// </summary>
public sealed class FileTools
{
    private readonly string _workRoot;
    private readonly string? _frameworksRoot;
    private readonly string? _ownFolder;
    private readonly string? _parentFolder;

    public FileTools(
        string workRoot,
        string? frameworksRoot = null,
        string? ownFolderAbsolutePath = null,
        string? parentFolderAbsolutePath = null)
    {
        _workRoot = Path.GetFullPath(workRoot);
        Directory.CreateDirectory(_workRoot);
        _frameworksRoot = string.IsNullOrWhiteSpace(frameworksRoot)
            ? null
            : Path.GetFullPath(frameworksRoot);
        _ownFolder = string.IsNullOrWhiteSpace(ownFolderAbsolutePath)
            ? null
            : Path.GetFullPath(ownFolderAbsolutePath);
        _parentFolder = string.IsNullOrWhiteSpace(parentFolderAbsolutePath)
            ? null
            : Path.GetFullPath(parentFolderAbsolutePath);
        if (_ownFolder is not null)
        {
            Directory.CreateDirectory(_ownFolder);
        }
    }

    public string WorkRoot => _workRoot;

    /// <summary>書き込み可能な専用フォルダ（絶対パス。範囲指定なしでは null）。</summary>
    public string? OwnFolder => _ownFolder;

    private static bool IsUnderPath(string fullPath, string directory)
    {
        var dir = Path.GetFullPath(directory).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullPath, dir, StringComparison.OrdinalIgnoreCase)
               || fullPath.StartsWith(
                   dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || fullPath.StartsWith(
                   dir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 指定パスを絶対パスへ解決する。絶対パスはそのまま、旧形式の論理パス
    /// frameworks/&lt;名前&gt;/... は新しい置き場所へ、相対パスは作業ルート基準。
    /// 範囲の可否は呼び出し側（読み／書き）で検査する。
    /// </summary>
    private string ResolvePath(string path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }
        var normalized = trimmed.Replace('\\', '/');
        if (_frameworksRoot is not null
            && normalized.StartsWith(
                FrameworkWorkspace.LegacyFrameworksDirectoryName + "/",
                StringComparison.OrdinalIgnoreCase))
        {
            var rest = normalized[
                (FrameworkWorkspace.LegacyFrameworksDirectoryName.Length + 1)..];
            return Path.GetFullPath(Path.Combine(_frameworksRoot, rest));
        }
        return Path.GetFullPath(Path.Combine(_workRoot, trimmed));
    }

    /// <summary>相対パスを作業ルート内に解決する。外へ出る指定は例外（互換用の口）。</summary>
    public string ResolveInsideRoot(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_workRoot, relativePath));
        if (!IsUnderPath(full, _workRoot))
        {
            throw new InvalidOperationException($"作業ルート外へのアクセスは禁止されています: {relativePath}");
        }
        return full;
    }

    /// <summary>読み取り可否を検査し、解決済みフルパスを返す。範囲外は例外。</summary>
    private string ResolveReadable(string path)
    {
        var full = ResolvePath(path);
        if (_ownFolder is null)
        {
            // 範囲指定なし: 作業ルート配下のみ
            if (IsUnderPath(full, _workRoot))
            {
                return full;
            }
            throw new InvalidOperationException(
                $"作業ルート外へのアクセスは禁止されています: {path}");
        }
        if (IsUnderPath(full, _ownFolder)
            || (_parentFolder is not null && IsUnderPath(full, _parentFolder))
            || IsUnderPath(full, _workRoot))
        {
            // 作業ルート配下の旧 frameworks/ 領域は、移行済み実体の読み取りとして
            // 自・派生元分だけ許す（他枠組みの旧フォルダは遮断）
            if (IsLegacyFrameworksPath(full) && !IsOwnOrParentLegacyPath(full))
            {
                throw Forbidden(path);
            }
            return full;
        }
        throw Forbidden(path);
    }

    private InvalidOperationException Forbidden(string path) => new(
        $"アクセス可能な範囲外です: {path}" +
        $"（自分のフォルダ: {_ownFolder}" +
        (_parentFolder is not null ? $"、派生元（読み取りのみ）: {_parentFolder}" : string.Empty) +
        $"、共有領域（読み取りのみ）: {_workRoot}）");

    /// <summary>作業ルート配下の旧 frameworks/ 領域か。</summary>
    private bool IsLegacyFrameworksPath(string fullPath) =>
        IsUnderPath(fullPath, Path.Combine(
            _workRoot, FrameworkWorkspace.LegacyFrameworksDirectoryName));

    /// <summary>旧 frameworks/ 領域のうち、自・派生元のフォルダ分か。</summary>
    private bool IsOwnOrParentLegacyPath(string fullPath)
    {
        var legacyRoot = Path.Combine(
            _workRoot, FrameworkWorkspace.LegacyFrameworksDirectoryName);
        foreach (var folder in new[] { _ownFolder, _parentFolder })
        {
            if (folder is null)
            {
                continue;
            }
            var leaf = Path.GetFileName(folder.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (IsUnderPath(fullPath, Path.Combine(legacyRoot, leaf)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 書き込み先を解決する。自フォルダ配下はそのまま、共有領域（作業ルート）
    /// への相対指定は自フォルダ配下へ振り替え、派生元・他枠組み・範囲外への
    /// 書き込みは例外。戻り値は実際に保存する絶対パス。
    /// </summary>
    private string ResolveWritable(string path)
    {
        var full = ResolvePath(path);
        if (_ownFolder is null)
        {
            if (IsUnderPath(full, _workRoot))
            {
                return full;
            }
            throw new InvalidOperationException(
                $"作業ルート外へのアクセスは禁止されています: {path}");
        }
        if (IsUnderPath(full, _ownFolder))
        {
            return full;
        }
        if (_parentFolder is not null && IsUnderPath(full, _parentFolder))
        {
            throw new InvalidOperationException(
                $"派生元の作業フォルダは読み取り専用です: {path}" +
                $"（書き込み先は {_ownFolder} 配下にしてください）");
        }
        if (_frameworksRoot is not null && IsUnderPath(full, _frameworksRoot))
        {
            throw new InvalidOperationException(
                $"自分の作業フォルダ以外への書き込みは禁止されています: {path}" +
                $"（書き込み先は {_ownFolder} 配下にしてください）");
        }
        if (IsUnderPath(full, _workRoot))
        {
            if (IsLegacyFrameworksPath(full))
            {
                throw new InvalidOperationException(
                    $"自分の作業フォルダ以外への書き込みは禁止されています: {path}" +
                    $"（書き込み先は {_ownFolder} 配下にしてください）");
            }
            // 共有領域への書き込みは自フォルダ配下へ振り替える
            var relative = Path.GetRelativePath(_workRoot, full);
            return Path.Combine(_ownFolder, relative);
        }
        throw Forbidden(path);
    }

    /// <summary>
    /// ファイル一覧を返す。対象は作業ルート（相対パス）か、自・派生元フォルダ
    /// （絶対パス）。共有領域分は作業ルートからの相対パス、自・派生元分は
    /// 絶対パスで返す（成果物の所在が実体と一致するように）。
    /// </summary>
    public IReadOnlyList<string> ListFiles(string directory = ".", string searchPattern = "*")
    {
        var dir = ResolveReadable(directory);
        if (!Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }
        return Directory.GetFiles(dir, searchPattern, SearchOption.TopDirectoryOnly)
            .Where(f => IsReadableFile(f))
            .Select(f => IsUnderPath(f, _workRoot) && !IsLegacyFrameworksPath(f)
                ? Path.GetRelativePath(_workRoot, f)
                : f)
            .ToList();
    }

    private bool IsReadableFile(string fullPath)
    {
        if (_ownFolder is null)
        {
            return IsUnderPath(fullPath, _workRoot);
        }
        if (IsLegacyFrameworksPath(fullPath))
        {
            return IsOwnOrParentLegacyPath(fullPath);
        }
        return IsUnderPath(fullPath, _ownFolder)
               || (_parentFolder is not null && IsUnderPath(fullPath, _parentFolder))
               || IsUnderPath(fullPath, _workRoot);
    }

    /// <summary>
    /// テキストを読む。startLine（1始まり）を指定すると、その行から lineCount 行だけを返す
    /// 部分読み込みになる（全文読み込みのコストを避けるため、読み込みツールに統合した）。
    /// </summary>
    public async Task<string> ReadTextAsync(
        string path,
        int? startLine = null,
        int? lineCount = null,
        CancellationToken cancellationToken = default)
    {
        var full = ResolveReadable(path);
        if (startLine is null)
        {
            return await File.ReadAllTextAsync(full, cancellationToken);
        }
        if (startLine < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(startLine), "startLine は 1 以上で指定してください。");
        }
        var lines = await File.ReadAllLinesAsync(full, cancellationToken);
        var take = lineCount ?? lines.Length;
        return string.Join(Environment.NewLine, lines.Skip(startLine.Value - 1).Take(take));
    }

    /// <summary>
    /// 正規表現でマッチした箇所をまとめて置換する（複数箇所の一括修正用）。
    /// replacement では $1 などのグループ参照が使える（.NET 標準の置換文字列）。
    /// マッチが無い場合と正規表現が不正な場合は例外。正規表現の暴走を避けるためタイムアウト付き。
    /// 置換は書き込みのため、自フォルダ配下だけに限る（範囲指定時）。
    /// </summary>
    public async Task<int> ReplaceRegexAsync(
        string path,
        string pattern,
        string replacement,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            throw new ArgumentException("正規表現パターンが空です。", nameof(pattern));
        }
        var full = ResolveWritable(path);
        var content = await File.ReadAllTextAsync(full, cancellationToken);
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"正規表現が不正です: {ex.Message}", ex);
        }
        var count = regex.Count(content);
        if (count == 0)
        {
            throw new InvalidOperationException($"正規表現にマッチする箇所がありません: {path}");
        }
        var replaced = regex.Replace(content, replacement);
        await File.WriteAllTextAsync(full, replaced, cancellationToken);
        return count;
    }

    /// <summary>テキストを書き出し、実際に保存した絶対パスを返す。</summary>
    public async Task<string> WriteTextAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        var full = ResolveWritable(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        await File.WriteAllTextAsync(full, content, cancellationToken);
        return full;
    }
}
