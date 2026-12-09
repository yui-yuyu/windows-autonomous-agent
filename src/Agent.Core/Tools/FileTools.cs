using System.Text.RegularExpressions;

namespace Agent.Core.Tools;

/// <summary>
/// ファイル基本ツール（ネイティブ実装）。作業ルートフォルダ外へは出ない。
/// 一覧／読み（行範囲の部分読み込み対応）／書き／置換を提供する。
/// 移動・削除は承認必須のため次段階で追加する。
/// </summary>
public sealed class FileTools
{
    private readonly string _workRoot;

    public FileTools(string workRoot)
    {
        _workRoot = Path.GetFullPath(workRoot);
        Directory.CreateDirectory(_workRoot);
    }

    public string WorkRoot => _workRoot;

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

    public IReadOnlyList<string> ListFiles(string relativeDirectory = ".", string searchPattern = "*")
    {
        var dir = ResolveInsideRoot(relativeDirectory);
        if (!Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }
        return Directory.GetFiles(dir, searchPattern, SearchOption.TopDirectoryOnly)
            .Select(f => Path.GetRelativePath(_workRoot, f))
            .ToList();
    }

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
        var full = ResolveInsideRoot(relativePath);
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
    /// ファイル内の文字列を置換して書き戻す（全文の読み直し・書き直しを避けるための置換ツール）。
    /// oldText が見つからない場合は例外。複数ヒット時は allowMultiple が false なら例外にし、
    /// 置換した件数を返す。
    /// </summary>
    public async Task<int> ReplaceTextAsync(
        string relativePath,
        string oldText,
        string newText,
        bool allowMultiple = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            throw new ArgumentException("置換元の文字列が空です。", nameof(oldText));
        }
        var full = ResolveInsideRoot(relativePath);
        var content = await File.ReadAllTextAsync(full, cancellationToken);
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(oldText, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += oldText.Length;
        }
        if (count == 0)
        {
            throw new InvalidOperationException($"置換元の文字列が見つかりません: {relativePath}");
        }
        if (count > 1 && !allowMultiple)
        {
            throw new InvalidOperationException(
                $"置換元の文字列が {count} 件ヒットしました。一意に特定できる文字列にするか、allowMultiple を有効にしてください: {relativePath}");
        }
        var replaced = content.Replace(oldText, newText, StringComparison.Ordinal);
        await File.WriteAllTextAsync(full, replaced, cancellationToken);
        return count;
    }

    /// <summary>
    /// 正規表現でマッチした箇所をまとめて置換する（複数箇所の一括修正用）。
    /// replacement では $1 などのグループ参照が使える（.NET 標準の置換文字列）。
    /// マッチが無い場合と正規表現が不正な場合は例外。正規表現の暴走を避けるためタイムアウト付き。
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
        var full = ResolveInsideRoot(relativePath);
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

    public async Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default)
    {
        var full = ResolveInsideRoot(relativePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        await File.WriteAllTextAsync(full, content, cancellationToken);
    }
}
