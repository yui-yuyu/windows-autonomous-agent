using System.Text.Json.Nodes;
using Agent.Core.Settings;

namespace Agent.Core.Engine.Runners.Worker.Maf;

/// <summary>
/// ワーカーセッション保存ファイルの削除（Issue #53 続き）。
/// 枠組みのアーカイブ時に、その枠組みのワーカーインスタンスが
/// 作られていれば WorkerSession.DiscardAsync が、作られていなければ
/// レジストリ経由でここが呼ばれる。どちらも同じ削除規則を使うため、
/// ファイルの所在と照合はここに集約する。
/// </summary>
internal static class WorkerSessionFiles
{
    /// <summary>
    /// 保存された枠組み Id が一致する場合だけ削除する。失敗は診断に留める。
    /// </summary>
    internal static void Delete(
        AgentSettings settings, string frameworkId,
        Action<string> diagnosticLog)
    {
        var path = settings.WorkerSessionFilePathFor(frameworkId);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }
            var wrapper = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
            if (savedFrameworkId != frameworkId)
            {
                // 別の枠組みのセッションファイルは消さない
                return;
            }
            File.Delete(path);
        }
        catch (Exception ex)
        {
            diagnosticLog($"ワーカーセッションの破棄に失敗しました: {ex.Message}");
        }
    }
}
