using Agent.Core.Engine.FrontDesk;
using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_move",
    "ファイルのみを移動・リネームする。移動先が既に存在する場合は上書きせず拒否する。",
    KnowledgeRole.Worker,
    CatalogSummary = "ファイル移動・リネーム",
    DefaultRoles = [KnowledgeRole.Worker])]
internal sealed class FileMoveTool(FileTools files, StepRecorder? recorder, ToolApprovalService? approvals = null)
{
    [Description("ファイルのみを移動する（同じフォルダ内ならリネーム）。移動元・先とも読み書き可能な場所に限り、読み取り専用の場合は振り替えず拒否する。移動先の親フォルダは自動作成し、既存ファイルは上書きしない。")]
    public async Task<string> MoveFile(
        [Description("移動元のファイルパス（主フォルダからの相対パスまたは絶対パス）")] string sourcePath,
        [Description("新しいファイル名を含む移動先（主フォルダからの相対パスまたは絶対パス）")] string destinationPath,
        CancellationToken cancellationToken = default)
    {
        async Task<string> Core() => $"移動しました: {sourcePath} → {await files.MoveFileAsync(sourcePath, destinationPath, approvals, cancellationToken)}";
        return recorder is null
            ? await Core()
            : await recorder.RecordAsync("file_move",
                StepRecorder.Summarize($"source={sourcePath}, destination={destinationPath}"),
                Core, result => result);
    }
}
