using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Agent.Core.Engine.FrontDesk;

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
    // 配列の境界と制御文字を明示しつつ、日本語のパスをそのまま表示する。
    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    private readonly ToolRegistry _registry;
    private readonly string? _workingDirectory;
    private readonly ToolApprovalService? _approvals;

    public CliToolRunner(ToolRegistry registry, string? workingDirectory = null,
        ToolApprovalService? approvals = null)
    {
        _approvals = approvals;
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

        // 承認待ちの間に呼び出し元が引数や台帳を変更しても、提示した内容だけを実行する。
        var path = def.Path;
        var id = def.Id;
        arguments = arguments.ToArray();
        if (def.AllowedArguments.Count > 0)
        {
            var first = arguments.Count > 0 ? arguments[0] : string.Empty;
            if (!def.AllowedArguments.Contains(first, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"ツール '{toolId}' の引数 '{first}' は許可されていません。許可引数: {string.Join(", ", def.AllowedArguments)}");
            }
        }

        var directory = _workingDirectory;
        if (def.RequiresApproval)
        {
            if (_approvals is null)
                throw new InvalidOperationException($"ツール '{id}' の承認窓口がありません。");
            directory ??= Environment.CurrentDirectory;
            var details = $"実行ファイル: {path}\n作業場所: {directory}\n引数: {JsonSerializer.Serialize(arguments, DisplayOptions)}";
            await _approvals.EnforceAsync(ToolAccess.RequireApproval, id, details, cancellationToken);
            _approvals.Stopping.ThrowIfCancellationRequested();
        }

        return await ProcessExecutor.RunAsync(id, path, arguments, directory,
            TimeSpan.FromSeconds(Math.Max(1, def.TimeoutSeconds)), cancellationToken);
    }
}
