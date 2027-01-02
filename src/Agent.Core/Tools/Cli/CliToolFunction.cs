using System.ComponentModel;

namespace Agent.Core.Tools;

/// <summary>
/// 登録済みCLIツール1件を MAF のツール関数として公開するホスト。
/// 生出力は文脈へ丸ごと入れず、上限を付けて構造化した要約を返す。
/// </summary>
public sealed class CliToolFunction
{
    /// <summary>標準出力／標準エラーの返却上限（文字数）。</summary>
    private const int MaxOutputChars = 8000;

    private readonly CliToolRunner _runner;
    private readonly string _toolId;
    private readonly StepRecorder? _recorder;
    private readonly string _traceName;

    public CliToolFunction(CliToolRunner runner, string toolId, StepRecorder? recorder = null, string? traceName = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _toolId = toolId;
        _recorder = recorder;
        _traceName = traceName ?? $"tool_{toolId}";
    }

    [Description("登録済みCLIツールを引数配列で実行し、終了コードと出力を返す。")]
    public async Task<string> RunAsync(
        [Description("引数の配列（並び順と形式はツールの使い方に従う）")] string[] arguments,
        CancellationToken cancellationToken = default)
    {
        var succeeded = true;
        async Task<string> Core()
        {
            var result = await _runner.RunAsync(_toolId, arguments, cancellationToken);
            // ランナーは例外にしないが、タイムアウトと終了コード≠0 はステップとして失敗扱いにする
            succeeded = !result.TimedOut && result.ExitCode == 0;
            var status = result.TimedOut
                ? "タイムアウトしました"
                : $"終了コード {result.ExitCode}";
            return $"""
                ツール '{_toolId}': {status}（所要 {result.Duration.TotalSeconds:0.0} 秒）
                --- stdout ---
                {Truncate(result.StandardOutput)}
                --- stderr ---
                {Truncate(result.StandardError)}
                """;
        }
        return _recorder is null
            ? await Core()
            : await _recorder.RecordAsync(_traceName,
                StepRecorder.Summarize($"args: {string.Join(" ", arguments)}"),
                Core, result => result, _ => succeeded);
    }

    private static string Truncate(string text) =>
        text.Length <= MaxOutputChars
            ? text
            : text[..MaxOutputChars] + $"\n…（長いため先頭 {MaxOutputChars} 文字で切りました。出力は成果物ファイルへ書き出してから参照してください）";
}
