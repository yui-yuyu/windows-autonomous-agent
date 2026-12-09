namespace Agent.Core.Tools;

/// <summary>
/// ファイル基本ツール（ネイティブ実装）。作業ルートフォルダ外へは出ない。
/// 骨格では一覧／読み／書きを提供する。移動・削除は承認必須のため次段階で追加する。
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

    public async Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var full = ResolveInsideRoot(relativePath);
        return await File.ReadAllTextAsync(full, cancellationToken);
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
