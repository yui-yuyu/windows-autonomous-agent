using System.Text.RegularExpressions;

namespace Agent.Core.Tools;

/// <summary>
/// ファイル基本ツール（ネイティブ実装）。作業ルートフォルダ外へは出ない。
/// 一覧／読み（行範囲の部分読み込み対応）／書き／正規表現置換を提供する。
/// 移動・削除は承認必須のため次段階で追加する。
///
/// 枠組み専用フォルダの範囲指定（Issue #35）: writableRelativeDirectory を
/// 渡すと、書き込みはそのフォルダ配下だけに限る。読み取りは自フォルダ＋
/// readOnlyRelativeDirectories（派生元フォルダ）＋共有領域（作業ルート直下の
/// 既存ファイル等。frameworks/ 配下以外）で、他の枠組みのフォルダは遮断する。
/// 共有領域への書き込み指定は、自フォルダ配下へ振り替える（既存スキルが
/// ルート直下へ書く前提でも壊れないようにするため。実際の保存先を返す）。
/// </summary>
public sealed class FileTools
{
    private readonly string _workRoot;
    private readonly string? _writableRelative;
    private readonly IReadOnlyList<string> _readOnlyRelatives;

    public FileTools(
        string workRoot,
        string? writableRelativeDirectory = null,
        IReadOnlyList<string>? readOnlyRelativeDirectories = null)
    {
        _workRoot = Path.GetFullPath(workRoot);
        Directory.CreateDirectory(_workRoot);
        _writableRelative = NormalizeRelative(writableRelativeDirectory);
        _readOnlyRelatives = (readOnlyRelativeDirectories ?? Array.Empty<string>())
            .Select(NormalizeRelative)
            .Where(r => r is not null)
            .Select(r => r!)
            .ToList();
        if (_writableRelative is not null)
        {
            Directory.CreateDirectory(Path.Combine(_workRoot, _writableRelative));
        }
    }

    public string WorkRoot => _workRoot;

    /// <summary>書き込み可能な専用フォルダ（作業ルートからの相対パス。範囲指定なしでは null）。</summary>
    public string? WritableRelativeDirectory => _writableRelative;

    private static string? NormalizeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            return null;
        }
        return relative.Trim().Replace('\\', '/').Trim('/');
    }

    /// <summary>相対パスを作業ルート内に解決する。外へ出る指定は例外。</summary>
    public string ResolveInsideRoot(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_workRoot, relativePath));
        if (!full.StartsWith(_workRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"作業ルート外へのアクセスは禁止されています: {relativePath}");
        }
        return full;
    }

    /// <summary>作業ルートからの相対パス表記（区切りは / に揃える）。</summary>
    private string ToRelative(string fullPath) =>
        Path.GetRelativePath(_workRoot, fullPath).Replace('\\', '/');

    private static bool IsUnder(string relative, string directory) =>
        relative == directory
        || relative.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>読み取り可否を検査し、解決済みフルパスを返す。範囲外は例外。</summary>
    private string ResolveReadable(string relativePath)
    {
        var full = ResolveInsideRoot(relativePath);
        if (_writableRelative is null)
        {
            return full;
        }
        var relative = ToRelative(full);
        if (relative == ".")
        {
            return full;
        }
        if (IsUnder(relative, _writableRelative)
            || _readOnlyRelatives.Any(d => IsUnder(relative, d)))
        {
            return full;
        }
        // 共有領域（frameworks/ 配下以外）は読み取り可。他の枠組みの
        // フォルダ（frameworks/ 配下で自・派生元以外）は遮断する
        if (!IsUnder(relative, FrameworkWorkspace.FrameworksDirectoryName))
        {
            return full;
        }
        throw new InvalidOperationException(
            $"他の枠組みの作業フォルダへのアクセスは禁止されています: {relativePath}" +
            $"（自分のフォルダ: {_writableRelative}" +
            (_readOnlyRelatives.Count > 0
                ? $"、派生元（読み取りのみ）: {string.Join(", ", _readOnlyRelatives)}"
                : string.Empty) +
            "）");
    }

    /// <summary>
    /// 書き込み先を解決する。自フォルダ配下はそのまま、共有領域への指定は
    /// 自フォルダ配下へ振り替え、派生元・他枠組みフォルダへの書き込みは例外。
    /// 戻り値は（フルパス, 実際の相対パス）。
    /// </summary>
    private (string Full, string Relative) ResolveWritable(string relativePath)
    {
        var full = ResolveInsideRoot(relativePath);
        var relative = ToRelative(full);
        if (_writableRelative is null)
        {
            return (full, relative);
        }
        if (IsUnder(relative, _writableRelative))
        {
            return (full, relative);
        }
        if (IsUnder(relative, FrameworkWorkspace.FrameworksDirectoryName))
        {
            throw new InvalidOperationException(
                $"自分の作業フォルダ以外への書き込みは禁止されています: {relativePath}" +
                $"（書き込み先は {_writableRelative} 配下にしてください）");
        }
        // 共有領域への書き込みは自フォルダ配下へ振り替える
        var redirected = $"{_writableRelative}/{relative}";
        return (Path.Combine(_workRoot, redirected), redirected);
    }

    public IReadOnlyList<string> ListFiles(string relativeDirectory = ".", string searchPattern = "*")
    {
        var dir = ResolveReadable(relativeDirectory);
        if (!Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }
        return Directory.GetFiles(dir, searchPattern, SearchOption.TopDirectoryOnly)
            .Select(f => Path.GetRelativePath(_workRoot, f))
            .Where(f => _writableRelative is null || IsReadableRelative(f.Replace('\\', '/')))
            .ToList();
    }

    private bool IsReadableRelative(string relative) =>
        _writableRelative is null
        || IsUnder(relative, _writableRelative)
        || _readOnlyRelatives.Any(d => IsUnder(relative, d))
        || !IsUnder(relative, FrameworkWorkspace.FrameworksDirectoryName);

    /// <summary>
    /// テキストを読む。startLine（1始まり）を指定すると、その行から lineCount 行だけを返す
    /// 部分読み込みになる（全文読み込みのコストを避けるため、読み込みツールに統合した）。
    /// </summary>
    public async Task<string> ReadTextAsync(
        string relativePath,
        int? startLine = null,
        int? lineCount = null,
        CancellationToken cancellationToken = default)
    {
        var full = ResolveReadable(relativePath);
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
        string relativePath,
        string pattern,
        string replacement,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            throw new ArgumentException("正規表現パターンが空です。", nameof(pattern));
        }
        var (full, _) = ResolveWritable(relativePath);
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
            throw new InvalidOperationException($"正規表現にマッチする箇所がありません: {relativePath}");
        }
        var replaced = regex.Replace(content, replacement);
        await File.WriteAllTextAsync(full, replaced, cancellationToken);
        return count;
    }

    /// <summary>テキストを書き出し、実際に保存した相対パスを返す。</summary>
    public async Task<string> WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default)
    {
        var (full, relative) = ResolveWritable(relativePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        await File.WriteAllTextAsync(full, content, cancellationToken);
        return relative;
    }
}
