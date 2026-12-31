using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_replace_regex",
    "ファイル内を正規表現で置換する。",
    KnowledgeRole.Worker,
    CatalogSummary = "正規表現置換",
    DefaultRoles = [KnowledgeRole.Worker])]
internal sealed class FileReplaceRegexTool(FileTools files, StepRecorder? recorder)
{
    [Description("ファイル内を正規表現で置換する。replacement では $1 などのグループ参照が使える。")]
    public async Task<string> ReplaceRegexAsync(
        [Description("ファイルの相対パス")] string relativePath,
        [Description("正規表現パターン")] string pattern,
        [Description("置換文字列（$1 等のグループ参照可）")] string replacement)
    {
        async Task<string> Core()
        {
            var count = await files.ReplaceRegexAsync(relativePath, pattern, replacement);
            return $"{count} 件を置換しました: {relativePath}";
        }
        return recorder is null
            ? await Core()
            : await recorder.RecordAsync("file_replace_regex",
                StepRecorder.Summarize($"path={relativePath}, pattern={pattern}, replacement={replacement}"),
                Core, result => result);
    }
}
