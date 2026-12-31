using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_write",
    "専用の作業フォルダへテキストファイルを書き出す。抽出結果やレポートの保存に使う。",
    KnowledgeRole.Worker,
    CatalogSummary = "テキスト書き出し",
    DefaultRoles = [KnowledgeRole.Worker])]
internal sealed class FileWriteTool(FileTools files, StepRecorder? recorder)
{
    [Description("テキストファイルを書き出す（フォルダは自動作成、上書き可。専用フォルダと読み書きの対象フォルダへ書ける。読み取りのみの対象フォルダへの絶対パス指定は遮断され、主フォルダが読み取りのみの場合の相対指定は専用フォルダへ振り替えられ、実際の保存先が返る）。")]
    public async Task<string> WriteTextAsync(
        [Description("ファイルのパス（専用フォルダ配下の絶対パス、または相対パス）")] string relativePath,
        [Description("書き込む内容")] string content)
    {
        async Task<string> Core()
        {
            var saved = await files.WriteTextAsync(relativePath, content);
            return $"書き込みました: {saved}（{content.Length} 文字）";
        }
        return recorder is null
            ? await Core()
            : await recorder.RecordAsync("file_write",
                StepRecorder.Summarize($"path={relativePath}, content（{content.Length} 文字）: {content}"),
                Core, result => result);
    }
}
