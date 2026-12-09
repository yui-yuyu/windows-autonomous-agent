using System.Diagnostics;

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
/// ツールのセットアップ一式（Issue #6）。セットアップ方針は「手動配置＋tools.json への
/// パス登録」で、同梱・自動ダウンロードはしない。tools.json を探索して読み込み、
/// 相対パスを解決した台帳と、起動時検証の結果を保持する。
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

    /// <summary>台帳に対するCLIランナー。</summary>
    public CliToolRunner CreateRunner() => new(Registry);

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
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            // 相対パスは tools.json のあるフォルダ基準で解決する
            var resolved = registry.All.Select(def => ResolveDefinition(def, baseDir)).ToList();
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

    private static ToolDefinition ResolveDefinition(ToolDefinition def, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(def.Path) || Path.IsPathRooted(def.Path))
        {
            return def;
        }
        return new ToolDefinition
        {
            Id = def.Id,
            DisplayName = def.DisplayName,
            Path = Path.GetFullPath(Path.Combine(baseDir, def.Path)),
            Description = def.Description,
            AllowedArguments = def.AllowedArguments,
            VersionArgs = def.VersionArgs,
            TimeoutSeconds = def.TimeoutSeconds,
            RequiresApproval = def.RequiresApproval,
        };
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
                def.Id, ToolStatus.Missing, $"ファイルが見つかりません: {def.Path}", def.Path);
        }
        if (def.VersionArgs.Count == 0)
        {
            return new ToolValidationResult(
                def.Id, ToolStatus.Ok, "配置あり（バージョン確認なし）", def.Path);
        }

        // バージョン確認は CliToolRunner の許可引数チェック対象外なので直接実行する
        var startInfo = new ProcessStartInfo
        {
            FileName = def.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in def.VersionArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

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
