using Agent.Core.Engine.FrontDesk;
using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_copy",
    "ファイルを1つコピーする（既存ファイルは上書き、フォルダは対象外）。更新日時などのメタデータの保持は保証しない。読み取り専用はコピー元のみ可。元と先がともに自分の専用成果物フォルダ内の場合のみ承認不要。",
    KnowledgeRole.Worker,
    CatalogSummary = "単一ファイルのコピー（上書き可）",
    DefaultRoles = [KnowledgeRole.Worker])]
internal sealed class FileCopyTool(FileTools files, StepRecorder? recorder, ToolApprovalService? approvals = null)
{
    [Description("元と先がともに自分の専用成果物フォルダ内の場合のみ承認不要。ファイルの内容のみコピーし、更新日時などのメタデータの保持は保証しない。保存先の親フォルダは自動作成し、既存ファイルは上書きする。読み取りのみの対象フォルダはコピー元にのみ指定できる。主フォルダが読み取りのみの場合、相対指定のコピー先は専用フォルダへ振り替え、実際の保存先を返す。")]
    public async Task<string> CopyFile(
        [Description("コピー元ファイルの相対パスまたは絶対パス")] string sourcePath,
        [Description("コピー先のファイル名を含む相対パス、または専用・読み書きフォルダ内の絶対パス")] string destinationPath,
        CancellationToken cancellationToken = default)
    {
        async Task<string> Core() => $"コピーしました: {await files.CopyFileAsync(sourcePath, destinationPath, approvals, cancellationToken)}";
        return recorder is null
            ? await Core()
            : await recorder.RecordAsync("file_copy",
                StepRecorder.Summarize($"source={sourcePath}, destination={destinationPath}"),
                Core, result => result);
    }
}
