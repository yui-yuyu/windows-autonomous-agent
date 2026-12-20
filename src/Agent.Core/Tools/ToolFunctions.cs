using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// FileTools を MAF のツール関数として公開するホスト。
/// 相対パスは主フォルダ基準、枠組み専用フォルダと対象フォルダは
/// 絶対パスで受ける。範囲外へは FileTools 側で遮断される（Issue #39）。
/// 大きな読み込み結果は文脈を圧迫しないよう上限で切る。
/// </summary>
public sealed class FileToolFunctions
{
    /// <summary>file_read の返却上限（文字数）。</summary>
    private const int MaxReadChars = 20000;

    /// <summary>file_list で返す項目数の上限。超えた分は省略表示にする。</summary>
    private const int MaxListEntries = 200;

    private readonly FileTools _files;
    private readonly StepRecorder? _recorder;

    public FileToolFunctions(FileTools files, StepRecorder? recorder = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _recorder = recorder;
    }

    [Description("ファイル一覧を返す。主フォルダ分は相対パス、専用・対象フォルダ分は絶対パス。結果の先頭行に実際に見たフォルダの絶対パスと件数が入るので、依頼されたフォルダと違う場合はそのフォルダの件数として報告しないこと。直下のみでサブフォルダの中身は含まない。各行は「パス サイズ 更新日（yy-MM-dd）」、フォルダは末尾 / でサイズなし。")]
    public string ListFiles(
        [Description("対象ディレクトリ（主フォルダからの相対パス、または専用・対象フォルダの絶対パス。既定は主フォルダ直下）")] string relativeDirectory = ".",
        [Description("検索パターン（例: *.pdf、*.xlsx）")] string searchPattern = "*")
    {
        string Core()
        {
            var listing = _files.ListDirectory(relativeDirectory, searchPattern);
            var header =
                $"{listing.Directory}（直下のみ） " +
                $"ファイル{listing.Files.Count}件 フォルダ{listing.SubdirectoryCount}件";
            if (listing.Entries.Count == 0)
            {
                return $"{header}\n（このフォルダ直下に該当項目はありません）";
            }
            var lines = listing.Entries.Take(MaxListEntries).Select(FormatEntry);
            var omitted = listing.Entries.Count - MaxListEntries;
            return header + "\n" + string.Join("\n", lines) +
                   (omitted > 0
                       ? $"\n…他{omitted}件省略（パターンで絞るかサブフォルダを指定）"
                       : string.Empty);
        }
        return _recorder is null
            ? Core()
            : _recorder.Record("file_list",
                StepRecorder.Summarize($"dir={relativeDirectory}, pattern={searchPattern}"),
                Core, result => result);
    }

    /// <summary>1項目を「パス サイズ 更新日」に短く整形する（追加は概ね15文字以内）。</summary>
    private static string FormatEntry(FileTools.DirectoryEntry entry)
    {
        var date = entry.Modified.ToString("yy-MM-dd");
        return entry.IsDirectory
            ? $"{entry.Path}/ {date}"
            : $"{entry.Path} {FormatSize(entry.SizeBytes ?? 0)} {date}";
    }

    /// <summary>サイズを最大4文字程度に丸める（例: 512B / 9.9K / 12K / 3.4M）。</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes}B";
        }
        var units = new[] { "K", "M", "G", "T" };
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value < 10
            ? $"{value:0.0}{units[unit]}"
            : $"{value:0}{units[unit]}";
    }

    [Description("テキストファイルを読む。行範囲を指定すると部分読み込みになる。")]
    public async Task<string> ReadTextAsync(
        [Description("ファイルのパス（主フォルダは相対パス、専用・対象フォルダは絶対パス）")] string relativePath,
        [Description("読み始めの行番号（1始まり。任意）")] int? startLine = null,
        [Description("読む行数（任意）")] int? lineCount = null)
    {
        async Task<string> Core()
        {
            var text = await _files.ReadTextAsync(relativePath, startLine, lineCount);
            return text.Length <= MaxReadChars
                ? text
                : text[..MaxReadChars] + $"\n…（長いため先頭 {MaxReadChars} 文字で切りました。続きは startLine を指定して読んでください）";
        }
        var range = startLine is null && lineCount is null
            ? string.Empty
            : $", startLine={startLine}, lineCount={lineCount}";
        return _recorder is null
            ? await Core()
            : await _recorder.RecordAsync("file_read",
                StepRecorder.Summarize($"path={relativePath}{range}"),
                Core, result => result);
    }

    [Description("テキストファイルを書き出す（フォルダは自動作成、上書き可。専用フォルダと読み書きの対象フォルダへ書ける。読み取りのみの対象フォルダへの絶対パス指定は遮断され、主フォルダが読み取りのみの場合の相対指定は専用フォルダへ振り替えられ、実際の保存先が返る）。")]
    public async Task<string> WriteTextAsync(
        [Description("ファイルのパス（専用フォルダ配下の絶対パス、または相対パス）")] string relativePath,
        [Description("書き込む内容")] string content)
    {
        async Task<string> Core()
        {
            var saved = await _files.WriteTextAsync(relativePath, content);
            return $"書き込みました: {saved}（{content.Length} 文字）";
        }
        return _recorder is null
            ? await Core()
            : await _recorder.RecordAsync("file_write",
                StepRecorder.Summarize($"path={relativePath}, content（{content.Length} 文字）: {content}"),
                Core, result => result);
    }

    [Description("ファイル内を正規表現で置換する。replacement では $1 などのグループ参照が使える。")]
    public async Task<string> ReplaceRegexAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("正規表現パターン")] string pattern,
        [Description("置換文字列（$1 等のグループ参照可）")] string replacement)
    {
        async Task<string> Core()
        {
            var count = await _files.ReplaceRegexAsync(relativePath, pattern, replacement);
            return $"{count} 件を置換しました: {relativePath}";
        }
        return _recorder is null
            ? await Core()
            : await _recorder.RecordAsync("file_replace_regex",
                StepRecorder.Summarize($"path={relativePath}, pattern={pattern}, replacement={replacement}"),
                Core, result => result);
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
        [Description("引数の配列（並び順と形式はツールの使い方に従う）")] string[] arguments)
    {
        var succeeded = true;
        async Task<string> Core()
        {
            var result = await _runner.RunAsync(_toolId, arguments);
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

/// <summary>
/// Execute セッションへ渡すツール一式を組み立てる。
/// ファイル基本ツールはスキルの付属品ではなく常備装備として、スキルの有無や
/// 許可リストにかかわらず常に渡す。CLI ツールはスキルが宣言したものだけを渡し、
/// 許可外のツール、検証NG（未配置・エラー）のツールはセッションに渡さない。
/// </summary>
public static class ExecuteToolBuilder
{
    /// <summary>ファイル基本ツールを指す予約id（許可リストに含まれていても CLI としては扱わない）。</summary>
    public const string FileToolId = "file";

    /// <summary>
    /// ツールを組み立てる。allowedToolIds は CLI ツールの許可リストとして使う
    /// （通常はスキルが宣言したツール一覧）。使えなかった許可 CLI ツールは
    /// notes に理由を残す（呼び出し側がプロンプトへ注意書きとして載せる）。
    /// includedCliToolIds を渡すと、実際にセッションへ渡した CLI ツールの id を
    /// そこへ集める（呼び出し側がツール基準スキルを引くために使う）。
    /// CLI の作業ディレクトリは fileTools の作業ルートになる。
    /// stepRecorder を渡すと、全ホストの呼び出しがトレースとして記録される。
    /// </summary>
    public static IList<AITool> Build(
        IReadOnlyCollection<string> allowedToolIds,
        FileTools fileTools,
        ToolSetup? toolSetup,
        ICollection<string> notes,
        ICollection<string>? includedCliToolIds = null,
        StepRecorder? stepRecorder = null)
    {
        var tools = new List<AITool>();
        var allowed = new HashSet<string>(allowedToolIds, StringComparer.OrdinalIgnoreCase);

        // ファイル基本ツールは常備装備: 常に渡す
        var fileHost = new FileToolFunctions(fileTools, stepRecorder);
        tools.Add(Create(fileHost, nameof(FileToolFunctions.ListFiles), "file_list",
            "ファイル一覧を返す。棚卸しに使う。"));
        tools.Add(Create(fileHost, nameof(FileToolFunctions.ReadTextAsync), "file_read",
            "テキストファイルを読む（行範囲の部分読み込み可）。"));
        tools.Add(Create(fileHost, nameof(FileToolFunctions.WriteTextAsync), "file_write",
            "専用の作業フォルダへテキストファイルを書き出す。抽出結果やレポートの保存に使う。"));
        tools.Add(Create(fileHost, nameof(FileToolFunctions.ReplaceRegexAsync), "file_replace_regex",
            "ファイル内を正規表現で置換する。"));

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
            // CLI の作業ディレクトリは作業ルート（相対パスは作業ルート基準で解決される）
            var functionName = $"tool_{SanitizeFunctionName(def.Id)}";
            var host = new CliToolFunction(
                toolSetup.CreateRunner(fileTools.WorkRoot), def.Id, stepRecorder, functionName);
            var description = string.IsNullOrWhiteSpace(def.Description)
                ? $"CLIツール '{def.DisplayName}' を実行する。"
                : def.Description;
            if (def.AllowedArguments.Count > 0)
            {
                description += $" 第1引数は次のいずれか: {string.Join(", ", def.AllowedArguments)}。";
            }
            tools.Add(Create(host, nameof(CliToolFunction.RunAsync), functionName, description));
            includedCliToolIds?.Add(def.Id);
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

/// <summary>
/// プランナー（計画担当）のセッションへ渡す読み取り専用ツールを組み立てる。
/// プランナーは過去の成果物（アウトプット）を実物で確認してから次の短期ゴールや
/// ロードマップの見直しを決めるため、file_list / file_read だけを渡す。
/// 書き込み系（file_write / file_replace_regex）は渡さない（計画と実行の分離）。
/// </summary>
public static class PlannerToolBuilder
{
    /// <summary>読み取り専用ツール（file_list / file_read）を組み立てる。</summary>
    public static IList<AITool> Build(FileTools fileTools)
    {
        var host = new FileToolFunctions(fileTools);
        return new List<AITool>
        {
            Create(host, nameof(FileToolFunctions.ListFiles), "file_list",
                "ファイル一覧を返す。成果物の棚卸しに使う。"),
            Create(host, nameof(FileToolFunctions.ReadTextAsync), "file_read",
                "テキストファイルを読む（行範囲の部分読み込み可）。過去の成果物の実物確認に使う。"),
        };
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
}
