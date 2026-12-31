using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_read",
    "テキストファイルを読む（行範囲の部分読み込み可）。",
    KnowledgeRole.Worker, KnowledgeRole.Planner,
    CatalogSummary = "テキスト読み、行範囲指定可",
    DefaultRoles = [KnowledgeRole.Worker, KnowledgeRole.Planner])]
[ToolDescription(KnowledgeRole.Planner, "テキストファイルを読む（行範囲の部分読み込み可）。過去の成果物の実物確認に使う。")]
internal sealed class FileReadTool(FileTools files, StepRecorder? recorder)
{
    private const int MaxReadChars = 20000;

    [Description("テキストファイルを読む。行範囲を指定すると部分読み込みになる。")]
    public async Task<string> ReadTextAsync(
        [Description("ファイルのパス（主フォルダは相対パス、専用・対象フォルダは絶対パス）")] string relativePath,
        [Description("読み始めの行番号（1始まり。任意）")] int? startLine = null,
        [Description("読む行数（任意）")] int? lineCount = null)
    {
        async Task<string> Core()
        {
            var text = await files.ReadTextAsync(relativePath, startLine, lineCount);
            return text.Length <= MaxReadChars
                ? text
                : text[..MaxReadChars] + $"\n…（長いため先頭 {MaxReadChars} 文字で切りました。続きは startLine を指定して読んでください）";
        }
        var range = startLine is null && lineCount is null
            ? string.Empty
            : $", startLine={startLine}, lineCount={lineCount}";
        return recorder is null
            ? await Core()
            : await recorder.RecordAsync("file_read",
                StepRecorder.Summarize($"path={relativePath}{range}"),
                Core, result => result);
    }
}
