using System.Text.Json;
using System.Text.Json.Nodes;
using Agent.Core.Engine.Transport;

namespace Agent.Core.Engine.Runners.Maf.Sessions;

/// <summary>
/// 継続セッション保存ファイルの共通部品（Issue #53 続き）。
/// ワーカー／プランナー／窓口のセッション管理で共通する
/// 「ラッパーJSONの読み取り」「保存」「セッション要素の取り出し」だけを
/// ここに置く。紐づけの照合（枠組み・版・形式版）と保存内容の組み立ては
/// 役割ごとのセッションクラス側に残す。継承ではなく静的ヘルパーとして使う。
/// </summary>
internal static class AgentSessionFileStore
{
    /// <summary>
    /// 保存ファイルのラッパーJSONを読む。ファイルが無ければ null。
    /// 壊れている場合は例外を投げ、呼び出し側が診断＋新規セッションへ倒す。
    /// </summary>
    internal static async Task<JsonObject?> ReadWrapperAsync(
        string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        return JsonNode.Parse(text) as JsonObject;
    }

    /// <summary>ラッパーからセッション本体のJSON要素を取り出す（無ければ null）。</summary>
    internal static JsonElement? SessionElement(JsonObject? wrapper) =>
        wrapper?["session"] is JsonNode sessionNode
            ? JsonDocument.Parse(sessionNode.ToJsonString()).RootElement
            : null;

    /// <summary>
    /// ラッパーJSONをファイルへ保存する（保存先フォルダは無ければ作る）。
    /// 失敗時の扱い（診断通知して続行）は呼び出し側が決める。
    /// </summary>
    internal static async Task WriteWrapperAsync(
        string path, JsonObject wrapper, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        // 同じディレクトリで書き終えてから、初回も上書きも一度の移動で確定する。
        var temporaryPath = Path.Combine(dir ?? string.Empty, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(temporaryPath,
                wrapper.ToJsonString(JsonFormatting.ReadableOptions), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }
}
