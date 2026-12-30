using System.Text.Json.Nodes;
using Agent.Core.Settings;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// ワーカーセッション保存ファイルの削除（Issue #53 続き）。
/// 枠組みのアーカイブ時に、その枠組みのワーカーインスタンスが
/// 作られていればインスタンスの DiscardSessionAsync が、作られていなければ
/// レジストリ経由でここが呼ばれる。どちらも同じ削除規則を使うため、
/// ファイルの所在と照合はここに集約する。
/// </summary>
internal static class WorkerSessionFiles
{
    /// <summary>
    /// その枠組みの保存ファイル（枠組み単位のファイルと、旧形式の単一
    /// ファイル）を削除する。メモリ上にその枠組みのセッションがあった
    /// （ownedInMemory）場合は枠組み単位のファイルを照合なしで消し、
    /// 旧形式の単一ファイルは移行前の別枠組みのものかもしれないため、
    /// 紐づけ（frameworkId）を確認してから消す。インスタンスが無い場合は
    /// 両方とも紐づけを確認する。読み取り・削除の失敗は診断に留め、
    /// 処理は止めない。
    /// </summary>
    internal static void Delete(
        AgentSettings settings, string frameworkId, bool ownedInMemory,
        Action<string> diagnosticLog)
    {
        var frameworkPath = settings.WorkerSessionFilePathFor(frameworkId);
        foreach (var path in new[] { frameworkPath, settings.WorkerSessionFilePath })
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }
                if (!ownedInMemory || path == settings.WorkerSessionFilePath)
                {
                    var wrapper = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                    var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
                    if (savedFrameworkId is not null && savedFrameworkId != frameworkId)
                    {
                        // 別の枠組みのセッションファイルは消さない
                        continue;
                    }
                }
                File.Delete(path);
            }
            catch (Exception ex)
            {
                diagnosticLog($"ワーカーセッションの破棄に失敗しました: {ex.Message}");
            }
        }
    }
}
