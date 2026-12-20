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
/// 安全な文字だけの形へ書き換える（encrypted_content や call_id、本文は
/// そのまま保持する）。PipelineMessage.Response は外部から差し替えられない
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
