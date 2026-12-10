using System.Diagnostics;
using System.Text;

namespace Agent.Core.Tools;

/// <summary>起動時検証の結果区分。</summary>
public enum ToolStatus
{
    /// <summary>まだ検証していない。</summary>
    Unknown,
    /// <summary>配置され、疎通確認も取れている。</summary>
    Ok,
    /// <summary>exe が配置されていない。</summary>
    Missing,
    /// <summary>配置はあるが疎通確認に失敗した。</summary>
    Error,
}

/// <summary>ツール1件分の検証結果。</summary>
public sealed record ToolValidationResult(
    string ToolId,
    ToolStatus Status,
    string Detail,
    string ResolvedPath);

/// <summary>
/// ツールのセットアップ一式（Issue #6）。セットアップ方針は「手動配置のみ」で、
/// 同梱・自動ダウンロードはしない。tools.json の path はファイル名だけでよく、
/// 実行ファイルは「設定パス → 実行ファイルのフォルダ／tools.json のフォルダ →
/// 環境変数 PATH」の順に探索して解決する（絶対パス指定も後方互換で使える）。
/// tools.json を探索して読み込み、解決済みパスの台帳と、起動時検証の結果を保持する。
/// 検証OKなツールだけがエージェントのセッションに渡る（対応形式はツール依存になる）。
/// </summary>
public sealed class ToolSetup
{
    /// <summary>バージョン確認の上限時間。これを超えたら検証エラー扱いにする。</summary>
    private static readonly TimeSpan VersionCheckTimeout = TimeSpan.FromSeconds(10);

    private volatile IReadOnlyDictionary<string, ToolValidationResult> _statuses =
        new Dictionary<string, ToolValidationResult>();

    private ToolSetup(ToolRegistry registry, string? configPath, string? loadError)
    {
        Registry = registry;
        ConfigPath = configPath;
        LoadError = loadError;
    }

    /// <summary>パス解決済みのツール台帳。</summary>
    public ToolRegistry Registry { get; }

    /// <summary>読み込んだ tools.json のパス。見つからなければ null。</summary>
    public string? ConfigPath { get; }

    /// <summary>読み込みに失敗した場合の理由。正常時は null。</summary>
    public string? LoadError { get; }

    /// <summary>
    /// 台帳に対するCLIランナー。workingDirectory を渡すと、子プロセスの
    /// 作業ディレクトリになる（Execute では作業ルートを渡す）。
    /// </summary>
    public CliToolRunner CreateRunner(string? workingDirectory = null) =>
        new(Registry, workingDirectory);

    /// <summary>
    /// 既定の探索順で tools.json を読み込む:
    /// 1. 実行ファイル隣の config/tools.json
    /// 2. %AppData%\WindowsAutonomousAgent\tools.json
    /// 見つからない・壊れている場合でも例外にはせず、ツール無しで起動を継続する。
    /// </summary>
    public static ToolSetup Load()
    {
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsAutonomousAgent", "tools.json");
        return Load(new[]
        {
            Path.Combine(AppContext.BaseDirectory, "config", "tools.json"),
            appData,
        });
    }

    /// <summary>探索候補を明示して読み込む（検証用）。最初に存在したファイルを採用する。</summary>
    public static ToolSetup Load(IReadOnlyList<string> candidatePaths)
    {
        var path = candidatePaths.FirstOrDefault(File.Exists);
        if (path is null)
        {
            return new ToolSetup(new ToolRegistry(Array.Empty<ToolDefinition>()), null, null);
        }

        try
        {
            var registry = ToolRegistry.LoadFromFile(path);
            var configDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            // 実行ファイルの探索先: 実行ファイルのフォルダと tools.json のフォルダ
            var appFolders = new List<string> { AppContext.BaseDirectory, configDir };
            var resolved = registry.All.Select(def => ResolveDefinition(def, appFolders)).ToList();
            return new ToolSetup(new ToolRegistry(resolved), path, null);
        }
        catch (Exception ex)
        {
            // tools.json が壊れていてもアプリは落とさず、ツール無しで継続する
            return new ToolSetup(
                new ToolRegistry(Array.Empty<ToolDefinition>()), path,
                $"tools.json の読み込みに失敗しました: {ex.Message}");
        }
    }

    private static ToolDefinition ResolveDefinition(
        ToolDefinition def, IReadOnlyList<string> appFolders)
    {
        var resolved = ResolveExecutablePath(def.Path, def.Id, appFolders);
        if (resolved is null || string.Equals(resolved, def.Path, StringComparison.OrdinalIgnoreCase))
        {
            // 見つからない場合は設定値をそのまま残す（検証で「未配置」として表示される）
            return def;
        }
        return new ToolDefinition
        {
            Id = def.Id,
            DisplayName = def.DisplayName,
            Path = resolved,
            Description = def.Description,
            AllowedArguments = def.AllowedArguments,
            VersionArgs = def.VersionArgs,
            TimeoutSeconds = def.TimeoutSeconds,
            RequiresApproval = def.RequiresApproval,
        };
    }

    /// <summary>
    /// ツールの実行ファイルを解決する。探索順:
    /// 1. tools.json の path が実在すればそれを使う（絶対パス、または相対パスを
    ///    tools.json のフォルダ→実行ファイルのフォルダの順に当てはめる。後方互換）
    /// 2. path のファイル名部分（path 未設定ならツール ID から導いた名前）で、
    ///    実行ファイルのフォルダと tools.json のフォルダを探す
    /// 3. 同じファイル名で、環境変数 PATH の各フォルダを探す（where コマンド相当。
    ///    拡張子が無ければ .exe を補う）
    /// 見つかれば解決したフルパス、見つからなければ null を返す。
    /// </summary>
    public static string? ResolveExecutablePath(
        string? configuredPath, string toolId,
        IReadOnlyList<string> appFolders, string? pathEnvironment = null)
    {
        var configured = configuredPath?.Trim() ?? string.Empty;

        // 1. 設定パスそのもの
        if (configured.Length > 0)
        {
            if (Path.IsPathRooted(configured))
            {
                if (File.Exists(configured))
                {
                    return Path.GetFullPath(configured);
                }
            }
            else
            {
                // 相対パスは tools.json のフォルダ（appFolders の末尾）を先に当てる
                for (var i = appFolders.Count - 1; i >= 0; i--)
                {
                    var combined = Path.GetFullPath(Path.Combine(appFolders[i], configured));
                    if (File.Exists(combined))
                    {
                        return combined;
                    }
                }
            }
        }

        // 候補ファイル名: 設定パスのファイル名部分と、ツール ID 由来の名前
        var names = new List<string>();
        void AddName(string name)
        {
            if (name.Length == 0)
            {
                return;
            }
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
            if (!Path.HasExtension(name))
            {
                var withExe = name + ".exe";
                if (!names.Contains(withExe, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(withExe);
                }
            }
        }
        if (configured.Length > 0)
        {
            AddName(Path.GetFileName(configured));
        }
        AddName(toolId);

        // 2. 実行ファイルのフォルダと tools.json のフォルダ
        foreach (var folder in appFolders)
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(folder, name);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        // 3. 環境変数 PATH
        var pathEnv = pathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    /// <summary>全ツールの検証を行う（ファイル存在＋versionArgs があれば疎通確認）。</summary>
    public async Task ValidateAsync(CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, ToolValidationResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in Registry.All)
        {
            results[def.Id] = await ValidateOneAsync(def, cancellationToken);
        }
        _statuses = results;
    }

    private static async Task<ToolValidationResult> ValidateOneAsync(
        ToolDefinition def, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(def.Path) || !File.Exists(def.Path))
        {
            return new ToolValidationResult(
                def.Id, ToolStatus.Missing,
                $"ファイルが見つかりません（実行ファイルの隣・PATH も探索しました）: {def.Path}", def.Path);
        }
        if (def.VersionArgs.Count == 0)
        {
            return new ToolValidationResult(
                def.Id, ToolStatus.Ok, "配置あり（バージョン確認なし）", def.Path);
        }

        // バージョン確認は CliToolRunner の許可引数チェック対象外なので直接実行する
        var startInfo = CreateVersionCheckStartInfo(def);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(VersionCheckTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* 終了済み */ }
                return new ToolValidationResult(
                    def.Id, ToolStatus.Error,
                    $"バージョン確認がタイムアウトしました（{VersionCheckTimeout.TotalSeconds:0}秒）", def.Path);
            }

            var output = (await SafeReadAsync(stdoutTask) + await SafeReadAsync(stderrTask)).Trim();
            var firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).FirstOrDefault() ?? string.Empty;
            return process.ExitCode == 0
                ? new ToolValidationResult(def.Id, ToolStatus.Ok,
                    firstLine.Length > 0 ? firstLine : "疎通確認OK", def.Path)
                : new ToolValidationResult(def.Id, ToolStatus.Error,
                    $"バージョン確認が終了コード {process.ExitCode} で失敗しました", def.Path);
        }
        catch (Exception ex)
        {
            return new ToolValidationResult(
                def.Id, ToolStatus.Error, $"バージョン確認を実行できませんでした: {ex.Message}", def.Path);
        }
    }

    /// <summary>
    /// バージョン確認用の起動情報を作る。本体の実行（CliToolRunner）と同様、
    /// 出力は UTF-8 で読むことを明示する（未指定だと Windows のコードページで
    /// 解釈され、UTF-8 を出すツールの出力が文字化けする）。
    /// </summary>
    internal static ProcessStartInfo CreateVersionCheckStartInfo(ToolDefinition def)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = def.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in def.VersionArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }
        return startInfo;
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try { return await task; }
        catch (OperationCanceledException) { return string.Empty; }
    }

    /// <summary>検証結果を返す。未検証なら Unknown の結果を返す。</summary>
    public ToolValidationResult GetStatus(string toolId) =>
        _statuses.TryGetValue(toolId, out var result)
            ? result
            : new ToolValidationResult(toolId, ToolStatus.Unknown, "未検証", string.Empty);

    /// <summary>全ツールの検証結果（台帳の登録順）。</summary>
    public IReadOnlyList<ToolValidationResult> AllStatuses =>
        Registry.All.Select(def => GetStatus(def.Id)).ToList();

    /// <summary>そのツールをエージェントに渡してよいか（検証OKのものだけ）。</summary>
    public bool IsUsable(string toolId) => GetStatus(toolId).Status == ToolStatus.Ok;
}
