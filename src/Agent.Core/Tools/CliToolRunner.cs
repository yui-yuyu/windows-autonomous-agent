namespace Agent.Core.Tools;

/// <summary>CLI実行の構造化結果。生出力は文脈へ直接入れず、成果物+要約で渡す前提。</summary>
public sealed record CliToolResult(
    string ToolId,
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    TimeSpan Duration);

/// <summary>
/// 登録済みCLI exeの汎用ランナー。シェル経由ではなく ProcessStartInfo で
/// 引数を配列のまま渡し、インジェクションを防ぐ。
/// workingDirectory を渡すと子プロセスの作業ディレクトリに設定する
/// （Execute では作業ルートを渡し、CLI の相対パスを作業ルート基準にする）。
/// </summary>
public sealed class CliToolRunner
{
    private readonly ToolRegistry _registry;
    private readonly string? _workingDirectory;

    public CliToolRunner(ToolRegistry registry, string? workingDirectory = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : Path.GetFullPath(workingDirectory);
    }

    public async Task<CliToolResult> RunAsync(
        string toolId,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        // 登録外exeはここで弾く（制限はコード側で強制する）
        var def = _registry.GetRequired(toolId);

        if (def.AllowedArguments.Count > 0)
        {
            var first = arguments.Count > 0 ? arguments[0] : string.Empty;
            if (!def.AllowedArguments.Contains(first, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"ツール '{toolId}' の引数 '{first}' は許可されていません。許可引数: {string.Join(", ", def.AllowedArguments)}");
            }
        }

        return await ProcessExecutor.RunAsync(def.Id, def.Path, arguments, _workingDirectory,
            TimeSpan.FromSeconds(Math.Max(1, def.TimeoutSeconds)), cancellationToken);
    }
}
