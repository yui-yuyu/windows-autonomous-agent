using Agent.Core.Engine.FrontDesk;
using System.Text.RegularExpressions;
using Agent.Core.Settings;

namespace Agent.Core.Tools;

/// <summary>
/// ファイル基本ツール（ネイティブ実装）。
/// 一覧／読み／書き／コピー／移動／正規表現置換を提供する。
///
/// アクセス範囲（Issue #35、置き場所は Issue #39）:
/// - 作業ルート（入力文書の共有領域）: 相対パスで指定し、読み取りのみ
/// - 自枠組みの専用フォルダ（frameworksRoot 配下）: 絶対パスで指定し、読み書き可
/// - 派生元の専用フォルダ: 絶対パスで指定し、読み取りのみ
/// 他の枠組みのフォルダと範囲外の絶対パスは遮断する。
/// 共有領域への書き込み指定は自フォルダ配下へ振り替え、実際の保存先
/// （絶対パス）を返す。範囲指定なし（専用フォルダ未指定）の場合は従来どおり
/// 作業ルート配下の読み書きになる。
///
/// folders.json で対象フォルダを複数指定した場合は、共有領域がその一覧に
/// 置き換わる（sharedFolders）。相対パスは主フォルダ（先頭の読み書き、
/// 無ければ先頭）基準。読み書きフォルダへの書き込みはそのまま許可し、
/// 読み取りのみフォルダへの絶対パス指定の書き込みは遮断する。
/// 相対パスでの書き込みは、主フォルダが読み書きなら主フォルダへ、
/// 読み取りのみなら従来どおり自フォルダ配下へ振り替える。
/// </summary>
public sealed class FileTools
{
    private readonly string _workRoot;
    private readonly string? _frameworksRoot;
    private readonly string? _ownFolder;
    private readonly string? _parentFolder;
    private readonly IReadOnlyList<WorkFolder>? _sharedFolders;

    public FileTools(
        string workRoot,
        string? frameworksRoot = null,
        string? ownFolderAbsolutePath = null,
        string? parentFolderAbsolutePath = null,
        IReadOnlyList<WorkFolder>? sharedFolders = null)
    {
        _workRoot = Path.GetFullPath(workRoot);
        FileAccessScope.EnsureDirectory(_workRoot);
        _sharedFolders = sharedFolders is { Count: > 0 } ? sharedFolders : null;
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
            FileAccessScope.EnsureDirectory(_ownFolder);
        }
    }

    public string WorkRoot => _workRoot;

    /// <summary>書き込み可能な専用フォルダ（絶対パス。範囲指定なしでは null）。</summary>
    public string? OwnFolder => _ownFolder;

    private static bool IsUnderPath(string fullPath, string directory)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var dir = Path.GetFullPath(directory).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullPath, dir, comparison)
               || fullPath.StartsWith(
                   dir + Path.DirectorySeparatorChar, comparison)
               || fullPath.StartsWith(
                   dir + Path.AltDirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// 絶対パスはそのまま、相対パスは作業ルート基準で解決する。
    /// 範囲の可否は呼び出し側（読み／書き）で検査する。
    /// </summary>
    private string ResolvePath(string path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }
        return Path.GetFullPath(Path.Combine(_workRoot, trimmed));
    }

    /// <summary>読み取り可否を検査し、解決済みフルパスを返す。範囲外は例外。</summary>
    private string ResolveReadable(string path)
    {
        var full = ResolvePath(path);
        if (IsReadable(full))
        {
            return full;
        }
        if (_ownFolder is null)
        {
            throw new InvalidOperationException(
                $"作業ルート外へのアクセスは禁止されています: {path}");
        }
        throw Forbidden(path);
    }

    /// <summary>
    /// 指定パスを含む共有フォルダ（folders.json 指定時）。入れ子指定では
    /// 最も深い（パスの長い）フォルダのモードを優先する。
    /// </summary>
    private WorkFolder? FindSharedFolder(string fullPath) =>
        _sharedFolders?
            .Where(f => IsUnderPath(fullPath, f.Path))
            .OrderByDescending(f => f.Path.Length)
            .FirstOrDefault();

    /// <summary>共有領域（作業ルートまたは folders.json の対象フォルダ）配下か。</summary>
    private bool IsUnderSharedArea(string fullPath) =>
        _sharedFolders is not null
            ? FindSharedFolder(fullPath) is not null
            : IsUnderPath(fullPath, _workRoot);

    private InvalidOperationException Forbidden(string path) => new(
        $"アクセス可能な範囲外です: {path}" +
        $"（自分のフォルダ: {_ownFolder}" +
        (_parentFolder is not null ? $"、派生元（読み取りのみ）: {_parentFolder}" : string.Empty) +
        (_sharedFolders is not null
            ? $"、対象フォルダ: {string.Join(" / ", _sharedFolders.Select(f => f.Describe()))}）"
            : $"、共有領域（読み取りのみ）: {_workRoot}）"));

    private bool IsUnderFrameworksRoot(string fullPath) =>
        _frameworksRoot is not null && IsUnderPath(fullPath, _frameworksRoot);

    /// <summary>
    /// 書き込み先を解決する。自フォルダ配下はそのまま、共有領域（作業ルート）
    /// への相対指定は自フォルダ配下へ振り替え、派生元・他枠組み・範囲外への
    /// 書き込みは例外。戻り値は実際に保存する絶対パス。
    /// </summary>
    private string ResolveWritable(string path, bool allowRedirect = true)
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
        if (IsUnderFrameworksRoot(full))
        {
            throw new InvalidOperationException(
                $"自分の作業フォルダ以外への書き込みは禁止されています: {path}" +
                $"（書き込み先は {_ownFolder} 配下にしてください）");
        }
        if (IsUnderSharedArea(full))
        {
            if (!allowRedirect && FindSharedFolder(full)?.IsReadWrite != true)
            {
                throw new InvalidOperationException($"読み取り専用のフォルダは移動元・移動先に指定できません: {path}");
            }
            if (_sharedFolders is not null)
            {
                var folder = FindSharedFolder(full)!;
                if (folder.IsReadWrite)
                {
                    return full;
                }
                path ??= string.Empty;
                if (Path.IsPathRooted(path.Trim()))
                {
                    // 読み取りのみフォルダへの絶対パス指定は意図が明確なので遮断する
                    throw new InvalidOperationException(
                        $"読み取りのみの対象フォルダへは書き込めません: {path}" +
                        $"（書き込み先は {_ownFolder} 配下か、読み書きフォルダにしてください）");
                }
            }
            // 読み取りのみの対象フォルダや共有領域からの振り替え先を自フォルダ内に限定する。
            var relative = Path.GetRelativePath(_workRoot, full);
            var redirected = Path.GetFullPath(Path.Combine(_ownFolder, relative));
            if (!IsUnderPath(redirected, _ownFolder))
            {
                throw Forbidden(path);
            }
            return redirected;
        }
        throw Forbidden(path);
    }

    /// <summary>
    /// ファイル一覧を返す。対象は作業ルート（相対パス）か、自・派生元フォルダ
    /// （絶対パス）。共有領域分は作業ルートからの相対パス、自・派生元分は
    /// 絶対パスで返す（成果物の所在が実体と一致するように）。
    /// </summary>
    public IReadOnlyList<string> ListFiles(string directory = ".", string searchPattern = "*") =>
        ListDirectory(directory, searchPattern).Files;

    /// <summary>
    /// ファイル一覧と、実際に見たフォルダ（絶対パス）・直下のサブフォルダ数を
    /// 一緒に返す。存在しないフォルダは空一覧と区別できるよう例外にする。
    /// 「別のフォルダを見て0件」を依頼先フォルダの0件と誤認させないための形。
    /// </summary>
    public DirectoryListing ListDirectory(string directory = ".", string searchPattern = "*")
    {
        var dir = ResolveReadable(directory);
        if (searchPattern.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || Path.IsPathRooted(searchPattern) || searchPattern == "..")
        {
            throw new ArgumentException("検索パターンはファイル名のみ指定してください。", nameof(searchPattern));
        }
        using var scope = new FileAccessScope();
        DirectoryInfo folder;
        try
        {
            folder = new DirectoryInfo(scope.DirectoryPath(dir));
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new DirectoryNotFoundException(
                $"フォルダが存在しません: {dir}（指定: {directory}）" +
                "。存在しないフォルダを「ファイル0件」と報告しないこと。", ex);
        }
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            MatchType = MatchType.Win32
        };
        string Display(string f) =>
            IsUnderPath(f, _workRoot) && !IsUnderFrameworksRoot(f)
                ? Path.GetRelativePath(_workRoot, f)
                : f;
        var entries = new List<DirectoryEntry>();
        foreach (var item in folder.EnumerateDirectories("*", options).Cast<FileSystemInfo>()
                     .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                     .Concat(folder.EnumerateFiles(searchPattern, options)
                         .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var path = Path.Combine(dir, item.Name);
            if (IsReadable(path) && !item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                entries.Add(new DirectoryEntry(Display(path), item is DirectoryInfo,
                    item is FileInfo file ? file.Length : null, item.LastWriteTime));
            }
        }
        var files = entries.Where(e => !e.IsDirectory).Select(e => e.Path).ToList();
        return new DirectoryListing(
            dir, files, entries.Count(e => e.IsDirectory), entries);
    }

    /// <summary>ListDirectory の結果。Directory は実際に見た絶対パス。</summary>
    public sealed record DirectoryListing(
        string Directory,
        IReadOnlyList<string> Files,
        int SubdirectoryCount,
        IReadOnlyList<DirectoryEntry> Entries);

    /// <summary>一覧の1項目。フォルダは SizeBytes が null。</summary>
    public sealed record DirectoryEntry(
        string Path,
        bool IsDirectory,
        long? SizeBytes,
        DateTime Modified);

    private bool IsReadable(string fullPath)
    {
        if (_ownFolder is null)
        {
            return IsUnderPath(fullPath, _workRoot);
        }
        return IsUnderPath(fullPath, _ownFolder)
               || (_parentFolder is not null && IsUnderPath(fullPath, _parentFolder))
               || (!IsUnderFrameworksRoot(fullPath) && IsUnderSharedArea(fullPath));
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
        using var scope = new FileAccessScope();
        using var reader = new StreamReader(scope.OpenFile(full, FileAccess.Read));
        if (startLine is null)
        {
            return await reader.ReadToEndAsync(cancellationToken);
        }
        if (startLine < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(startLine), "startLine は 1 以上で指定してください。");
        }
        var lines = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lines.Add(line);
        }
        var take = lineCount ?? lines.Count;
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
        using var scope = new FileAccessScope();
        using var stream = scope.OpenFile(full, FileAccess.ReadWrite);
        using var reader = new StreamReader(stream, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken);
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
        await WriteAsync(stream, replaced, cancellationToken);
        return count;
    }

    private async Task<FileAccessScope.TransferState?> ApproveTransferAsync(string source, string destination, bool move,
        ToolApprovalService? approvals, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var access = _ownFolder is not null && IsUnderPath(source, _ownFolder)
            && IsUnderPath(destination, _ownFolder) ? ToolAccess.Allow : ToolAccess.RequireApproval;
        var state = FileAccessScope.ValidateTransfer(source, destination, access == ToolAccess.RequireApproval, move);
        if (approvals is null)
        {
            if (access != ToolAccess.Allow)
                throw new InvalidOperationException("承認サービスが利用できません。");
            return null;
        }
        var operation = move ? "移動" : "コピー";
        var details = $"{operation}元: {source}\n{operation}先: {destination}"
            + (move ? "\n移動先は上書きしません。" : state?.Destination is null ? "\n新規作成します。" : "\n既存ファイルは上書きします。")
            + "\n承認待ちの間に元または先が変更された場合は中断します。";
        await approvals.EnforceAsync(access, move ? "file_move" : "file_copy", details, token);
        return state;
    }

    public async Task<string> MoveFileAsync(string sourcePath, string destinationPath,
        ToolApprovalService? approvals, CancellationToken token = default)
    {
        var source = ResolveWritable(ResolveReadable(sourcePath), allowRedirect: false);
        var destination = ResolveWritable(destinationPath, allowRedirect: false);
        if (Directory.Exists(source) || Directory.Exists(destination) || Path.GetFileName(destination).Length == 0)
            throw new IOException("移動元・移動先にはファイル名を指定してください。");
        if (File.Exists(destination))
            throw new IOException($"移動先が既に存在します: {destination}");

        var state = await ApproveTransferAsync(source, destination, true, approvals, token);
        token.ThrowIfCancellationRequested();
        using var scope = new FileAccessScope();
        scope.MoveFile(source, destination, state?.Source);
        return destination;
    }

    public async Task<string> CopyFileAsync(string sourcePath, string destinationPath,
        ToolApprovalService? approvals, CancellationToken token = default)
    {
        var source = ResolveReadable(sourcePath);
        var destination = ResolveWritable(destinationPath);
        if (source == destination)
            throw new IOException("コピー元とコピー先が同じです。");

        var state = await ApproveTransferAsync(source, destination, false, approvals, token);
        token.ThrowIfCancellationRequested();
        using var scope = new FileAccessScope();
        using var input = scope.OpenFile(source, FileAccess.Read);
        state?.Source.Verify(input);
        // 承認時に存在した先は再作成せず、未作成なら排他的に新規作成する。
        using var output = state?.Destination is not null
            ? scope.OpenFile(destination, FileAccess.ReadWrite)
            : scope.OpenFile(destination, FileAccess.Write, createNew: state is not null);
        state?.Destination?.Verify(output);
        output.SetLength(0);
        input.CopyTo(output);
        return destination;
    }

    /// <summary>テキストを書き出し、実際に保存した絶対パスを返す。</summary>
    public async Task<string> WriteTextAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        var full = ResolveWritable(path);
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = new FileAccessScope();
        using var stream = scope.OpenFile(full, FileAccess.Write);
        await WriteAsync(stream, content, cancellationToken);
        return full;
    }

    private static async Task WriteAsync(FileStream stream, string content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        stream.SetLength(0);
        stream.Position = 0;
        using var writer = new StreamWriter(stream, leaveOpen: true);
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
    }
}
