using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Agent.Core.Engine;

/// <summary>
/// Meta Model API の Responses レスポンスを、OpenAI SDK / MAF が素直に読める
/// 形へ正規化する HTTP ハンドラ（Meta 経路にだけ差し込む。Azure 経路は不変）。
///
/// 実機（2026-12-20、muse-ember-1.1）では HTTP 200・status completed で
/// 正常な応答本文が返っているのに、クライアント側で
/// 「One of the identified items was in an invalid format.」
/// （FormatException の既定メッセージ）となり窓口送信が失敗した。
/// Azure 形式との差分は次のとおりで、どれが直接の原因かは特定できていない。
/// - reasoning 項目の id が "rs_&lt;resp&gt;:rs_&lt;uuid&gt;" の複合形式
/// - message 項目の id が "msg_&lt;uuid&gt;" 形式
/// - tools / instructions のエコーや top_logprobs 等、Azure 応答に無い
///   トップレベル項目が含まれる
/// そのため、SDK が読む前に本文を最小の正規形へ寄せる:
/// トップレベルは既知項目だけ残し、output 項目の id は種別ごとの接頭辞＋
/// 安全な文字だけの形へ書き換える。
/// さらに reasoning 項目の encrypted_content は Base64url 形式
/// （- と _ を含む）で返るが、SDK は通常の Base64 として読もうとして
/// FormatException（System.Text.Json.ThrowHelper）になる。そのため
/// レスポンス側で Base64url → 通常の Base64（パディング補完）へ変換し、
/// リクエスト側（履歴の送り返し）で通常の Base64 → Base64url へ戻して、
/// Meta が期待する形式で往復させる。変換できない値はその項目から
/// encrypted_content を落とし、応答自体は読める形にする。
/// PipelineMessage.Response は外部から差し替えられない
/// ため、パイプラインポリシーではなく HTTP ハンドラ層で書き換える。
/// 正規化に失敗した場合は元の本文のまま後段へ渡す（ベストエフォート）。
/// </summary>
public sealed class MetaResponseNormalizingHandler(HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    /// <summary>正規形として残すトップレベル項目。</summary>
    private static readonly string[] KeptTopLevelFields =
    [
        "id", "object", "status", "model", "output", "usage", "store",
        "created_at", "completed_at", "error", "incomplete_details",
        "reasoning", "tool_choice", "parallel_tool_calls", "truncation",
        "temperature", "top_p", "service_tier", "background",
        "max_output_tokens", "previous_response_id", "metadata", "text",
    ];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            ConvertRequestEncryptedContent(request);
        }
        catch
        {
            // 変換の失敗で呼び出し自体を失敗させない（元の本文で送る）
        }
        var response = await base.SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            Normalize(request, response);
        }
        catch
        {
            // 正規化の失敗で呼び出し自体を失敗させない（元の本文で後段へ）
        }
        return response;
    }

    private static void Normalize(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (response.StatusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
        {
            return;
        }
        // Responses 以外（モデル一覧等）は触らない
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        if (!path.EndsWith("/responses", StringComparison.Ordinal))
        {
            return;
        }
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
        {
            return;
        }
        if (JsonNode.Parse(body) is not JsonObject root
            || root["output"] is not JsonArray)
        {
            return;
        }

        var normalized = new JsonObject();
        foreach (var field in KeptTopLevelFields)
        {
            if (root[field] is { } value)
            {
                normalized[field] = value.DeepClone();
            }
        }
        if (normalized["output"] is JsonArray output)
        {
            foreach (var item in output.OfType<JsonObject>())
            {
                NormalizeItemId(item);
                ConvertEncryptedContent(item, toStandardBase64: true);
            }
        }
        var text = normalized.ToJsonString();
        if (string.Equals(text, body, StringComparison.Ordinal))
        {
            return;
        }
        var mediaType = response.Content.Headers.ContentType?.MediaType
                        ?? "application/json";
        response.Content = new StringContent(text, Encoding.UTF8, mediaType);
    }

    /// <summary>
    /// リクエスト本文（履歴の送り返し）の encrypted_content を通常の
    /// Base64 から Base64url へ戻す。保存済みセッションに Base64url の
    /// まま残っている値はそのまま送る（変換は冪等）。
    /// </summary>
    private static void ConvertRequestEncryptedContent(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        if (!path.EndsWith("/responses", StringComparison.Ordinal)
            || request.Content is null)
        {
            return;
        }
        var body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{')
            || JsonNode.Parse(body) is not JsonObject root)
        {
            return;
        }
        var changed = false;
        foreach (var item in FindEncryptedContentHolders(root))
        {
            changed |= ConvertEncryptedContent(item, toStandardBase64: false);
        }
        if (!changed)
        {
            return;
        }
        var mediaType = request.Content.Headers.ContentType?.MediaType
                        ?? "application/json";
        request.Content = new StringContent(
            root.ToJsonString(), Encoding.UTF8, mediaType);
    }

    private static IEnumerable<JsonObject> FindEncryptedContentHolders(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj.ContainsKey("encrypted_content"))
                {
                    yield return obj;
                }
                foreach (var child in obj.Select(pair => pair.Value).OfType<JsonNode>())
                {
                    foreach (var found in FindEncryptedContentHolders(child))
                    {
                        yield return found;
                    }
                }
                break;
            case JsonArray array:
                foreach (var child in array.OfType<JsonNode>())
                {
                    foreach (var found in FindEncryptedContentHolders(child))
                    {
                        yield return found;
                    }
                }
                break;
        }
    }

    /// <summary>
    /// encrypted_content の Base64 形式を変換する。レスポンス側は
    /// Base64url → 通常の Base64、リクエスト側はその逆。既に目的の形式の
    /// 値は触らない。デコードできない値は項目から落とす。
    /// 変更したら true。
    /// </summary>
    private static bool ConvertEncryptedContent(JsonObject item, bool toStandardBase64)
    {
        if (item["encrypted_content"]?.GetValue<string>() is not { } value
            || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        var isUrlSafe = value.Contains('-') || value.Contains('_');
        var isStandard = value.Contains('+') || value.Contains('/')
                         || value.EndsWith('=');
        if (toStandardBase64 && !isUrlSafe && isStandard)
        {
            return false;
        }
        if (!toStandardBase64 && isUrlSafe)
        {
            return false;
        }
        try
        {
            var standard = value.Replace('-', '+').Replace('_', '/');
            standard = standard.PadRight(
                standard.Length + (4 - standard.Length % 4) % 4, '=');
            var bytes = Convert.FromBase64String(standard);
            var converted = toStandardBase64
                ? Convert.ToBase64String(bytes)
                : Convert.ToBase64String(bytes)
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            if (string.Equals(converted, value, StringComparison.Ordinal))
            {
                return false;
            }
            item["encrypted_content"] = converted;
            return true;
        }
        catch (FormatException)
        {
            item.Remove("encrypted_content");
            return true;
        }
    }

    /// <summary>
    /// output 項目の id を種別ごとの接頭辞＋安全な文字（英数字・_・-）だけの
    /// 形へ書き換える。複合形式 "rs_&lt;resp&gt;:rs_&lt;uuid&gt;" は後半の
    /// 項目側 id を採用する。既に正規形の id はそのまま残す。
    /// </summary>
    private static void NormalizeItemId(JsonObject item)
    {
        var type = item["type"]?.GetValue<string>();
        var prefix = type switch
        {
            "reasoning" => "rs_",
            "message" => "msg_",
            "function_call" => "fc_",
            _ => null,
        };
        if (prefix is null || item["id"]?.GetValue<string>() is not { } id
            || string.IsNullOrWhiteSpace(id))
        {
            return;
        }
        // 複合形式は最後の区切り以降（項目側）を取る
        var tail = id[(id.LastIndexOf(':') + 1)..];
        var core = tail.StartsWith(prefix, StringComparison.Ordinal)
            ? tail[prefix.Length..]
            : tail;
        var safe = new string(core.Where(c =>
            char.IsAsciiLetterOrDigit(c) || c is '_' or '-').ToArray());
        if (safe.Length == 0)
        {
            safe = Guid.NewGuid().ToString("N");
        }
        item["id"] = prefix + safe;
    }
}

