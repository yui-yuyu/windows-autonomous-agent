using System.Diagnostics;
using System.Text;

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

        var startInfo = CreateStartInfo(def.Path, _workingDirectory);
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        var timedOut = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, def.TimeoutSeconds)));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* 終了済み */ }
        }

        stopwatch.Stop();
        var stdout = await SafeReadAsync(stdoutTask);
        var stderr = await SafeReadAsync(stderrTask);

        return new CliToolResult(
            ToolId: toolId,
            ExitCode: timedOut ? null : process.ExitCode,
            StandardOutput: stdout,
            StandardError: stderr,
            TimedOut: timedOut,
            Duration: stopwatch.Elapsed);
    }

    /// <summary>
    /// 子プロセスの起動情報を作る。標準出力／標準エラーは UTF-8 で読むことを明示する。
    /// 未指定だと Windows ではコンソールのコードページ（日本語環境では CP932）で
    /// 解釈され、UTF-8 を出すツール（xleak 等の Rust 製ツール）の日本語が文字化けする。
    /// 引数は ArgumentList 経由で Unicode のまま渡るため、日本語ファイル名は化けない。
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(string fileName, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workingDirectory is not null)
        {
            // 相対パスはこのフォルダ基準で解決される（アプリの CWD は継承しない）
            startInfo.WorkingDirectory = workingDirectory;
        }
        return startInfo;
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try { return await task; }
        catch (OperationCanceledException) { return string.Empty; }
    }
}
