using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_copy",
    "ファイルを1つコピーする（既存ファイルは上書き、フォルダは対象外）。更新日時などのメタデータの保持は保証しない。",
    KnowledgeRole.Worker,
    CatalogSummary = "単一ファイルのコピー（上書き可）",
    DefaultRoles = [KnowledgeRole.Worker])]
internal sealed class FileCopyTool(FileTools files, StepRecorder? recorder)
{
    [Description("ファイルの内容のみコピーし、更新日時などのメタデータの保持は保証しない。保存先の親フォルダは自動作成し、既存ファイルは上書きする。読み取りのみの対象フォルダはコピー元にのみ指定できる。主フォルダが読み取りのみの場合、相対指定のコピー先は専用フォルダへ振り替え、実際の保存先を返す。")]
    public string CopyFile(
        [Description("コピー元ファイルの相対パスまたは絶対パス")] string sourcePath,
        [Description("コピー先のファイル名を含む相対パス、または専用・読み書きフォルダ内の絶対パス")] string destinationPath)
    {
        string Core() => $"コピーしました: {files.CopyFile(sourcePath, destinationPath)}";
        return recorder is null
            ? Core()
            : recorder.Record("file_copy",
                StepRecorder.Summarize($"source={sourcePath}, destination={destinationPath}"),
                Core, result => result);
    }
}
