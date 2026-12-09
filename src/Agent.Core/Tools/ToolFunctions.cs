using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// FileTools を MAF のツール関数として公開するホスト。
/// パスはすべて作業ルート配下の相対パスで受け、ルート外へは FileTools 側で遮断される。
/// 大きな読み込み結果は文脈を圧迫しないよう上限で切る。
/// </summary>
public sealed class FileToolFunctions
{
    /// <summary>file_read の返却上限（文字数）。</summary>
    private const int MaxReadChars = 20000;

    private readonly FileTools _files;

    public FileToolFunctions(FileTools files)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
    }

    [Description("作業ルート内のファイル一覧（相対パス）を返す。")]
    public string ListFiles(
        [Description("対象ディレクトリ（作業ルートからの相対パス。既定はルート直下）")] string relativeDirectory = ".",
        [Description("検索パターン（例: *.pdf、*.xlsx）")] string searchPattern = "*")
    {
        var files = _files.ListFiles(relativeDirectory, searchPattern);
        return files.Count == 0
            ? "（該当ファイルなし）"
            : $"{files.Count} 件:\n" + string.Join("\n", files);
    }

    [Description("作業ルート内のテキストファイルを読む。行範囲を指定すると部分読み込みになる。")]
    public async Task<string> ReadTextAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("読み始めの行番号（1始まり。任意）")] int? startLine = null,
        [Description("読む行数（任意）")] int? lineCount = null)
    {
        var text = await _files.ReadTextAsync(relativePath, startLine, lineCount);
        return text.Length <= MaxReadChars
            ? text
            : text[..MaxReadChars] + $"\n…（長いため先頭 {MaxReadChars} 文字で切りました。続きは startLine を指定して読んでください）";
    }

    [Description("作業ルート内にテキストファイルを書き出す（フォルダは自動作成、上書き可）。")]
    public async Task<string> WriteTextAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("書き込む内容")] string content)
    {
        await _files.WriteTextAsync(relativePath, content);
        return $"書き込みました: {relativePath}（{content.Length} 文字）";
    }

    [Description("ファイル内の文字列を完全一致で置換する。複数ヒット時は allowMultiple が必要。")]
    public async Task<string> ReplaceTextAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("置換元の文字列")] string oldText,
        [Description("置換後の文字列")] string newText,
        [Description("複数ヒットをまとめて置換するか")] bool allowMultiple = false)
    {
        var count = await _files.ReplaceTextAsync(relativePath, oldText, newText, allowMultiple);
        return $"{count} 件を置換しました: {relativePath}";
    }

    [Description("ファイル内を正規表現で置換する。replacement では $1 などのグループ参照が使える。")]
    public async Task<string> ReplaceRegexAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("正規表現パターン")] string pattern,
        [Description("置換文字列（$1 等のグループ参照可）")] string replacement)
    {
        var count = await _files.ReplaceRegexAsync(relativePath, pattern, replacement);
        return $"{count} 件を置換しました: {relativePath}";
    }
}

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

    public CliToolFunction(CliToolRunner runner, string toolId)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _toolId = toolId;
    }

    [Description("登録済みCLIツールを引数配列で実行し、終了コードと出力を返す。")]
    public async Task<string> RunAsync(
        [Description("引数の配列。第1引数は許可されたサブコマンド／スイッチであること")] string[] arguments)
    {
        var result = await _runner.RunAsync(_toolId, arguments);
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

    private static string Truncate(string text) =>
        text.Length <= MaxOutputChars
            ? text
            : text[..MaxOutputChars] + $"\n…（長いため先頭 {MaxOutputChars} 文字で切りました。出力は成果物ファイルへ書き出してから参照してください）";
}

/// <summary>
/// Execute セッションへ渡すツール一式を、スキルの許可リストと検証結果から組み立てる。
/// 許可外のツール、検証NG（未配置・エラー）のツールはセッションに渡さない。
/// </summary>
public static class ExecuteToolBuilder
{
    /// <summary>ファイル基本ツールを指す予約id。</summary>
    public const string FileToolId = "file";

    /// <summary>
    /// ツールを組み立てる。使えなかった許可ツールは notes に理由を残す
    /// （呼び出し側がプロンプトへ注意書きとして載せる）。
    /// </summary>
    public static IList<AITool> Build(
        IReadOnlyCollection<string> allowedToolIds,
        FileTools fileTools,
        ToolSetup? toolSetup,
        ICollection<string> notes)
    {
        var tools = new List<AITool>();
        var allowed = new HashSet<string>(allowedToolIds, StringComparer.OrdinalIgnoreCase);

        if (allowed.Contains(FileToolId))
        {
            var host = new FileToolFunctions(fileTools);
            tools.Add(Create(host, nameof(FileToolFunctions.ListFiles), "file_list",
                "作業ルート内のファイル一覧を返す。棚卸しに使う。"));
            tools.Add(Create(host, nameof(FileToolFunctions.ReadTextAsync), "file_read",
                "作業ルート内のテキストファイルを読む（行範囲の部分読み込み可）。"));
            tools.Add(Create(host, nameof(FileToolFunctions.WriteTextAsync), "file_write",
                "作業ルート内にテキストファイルを書き出す。抽出結果やレポートの保存に使う。"));
            tools.Add(Create(host, nameof(FileToolFunctions.ReplaceTextAsync), "file_replace",
                "ファイル内の文字列を完全一致で置換する。"));
            tools.Add(Create(host, nameof(FileToolFunctions.ReplaceRegexAsync), "file_replace_regex",
                "ファイル内を正規表現で置換する。"));
        }

        foreach (var id in allowed.Where(id => !id.Equals(FileToolId, StringComparison.OrdinalIgnoreCase)))
        {
            if (toolSetup is null || !toolSetup.Registry.TryGet(id, out var def))
            {
                notes.Add($"ツール '{id}' は台帳に登録されていないため使用できません。");
                continue;
            }
            if (!toolSetup.IsUsable(id))
            {
                var status = toolSetup.GetStatus(id);
                notes.Add($"ツール '{id}' は検証NG（{status.Status}: {status.Detail}）のため使用できません。このツールが必要な形式はスキップ扱いにしてください。");
                continue;
            }
            var host = new CliToolFunction(toolSetup.CreateRunner(), def.Id);
            var description = string.IsNullOrWhiteSpace(def.Description)
                ? $"CLIツール '{def.DisplayName}' を実行する。"
                : def.Description;
            if (def.AllowedArguments.Count > 0)
            {
                description += $" 第1引数は次のいずれか: {string.Join(", ", def.AllowedArguments)}。";
            }
            tools.Add(Create(host, nameof(CliToolFunction.RunAsync), $"tool_{SanitizeFunctionName(def.Id)}", description));
        }
        return tools;
    }

    private static AIFunction Create(object host, string methodName, string name, string description)
    {
        var method = host.GetType().GetMethod(methodName)
                     ?? throw new InvalidOperationException($"メソッド {methodName} が見つかりません。");
        return AIFunctionFactory.Create(method, host, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
        });
    }

    /// <summary>関数名に使える文字（英数字・_・-）以外を _ に置換する。</summary>
    private static string SanitizeFunctionName(string id) =>
        Regex.Replace(id, "[^A-Za-z0-9_-]", "_");
}
