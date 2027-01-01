using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Agent.Core.Engine.Serialization;
using Agent.Core.Engine.Diagnostics;
using Agent.Core.Models;

namespace Agent.Runners.Maf.Diagnostics;

/// <summary>
/// HTTP パイプライン層で、実際に流れたリクエスト／レスポンスをセッションログへ記録するポリシー。
/// PipelinePosition.BeforeTransport で RequestSettingsPolicy の後ろに差し込むため、
/// 最終形の URL（api-version 付与後）やヘッダをそのまま残せる。
/// 秘密情報のマスキング: api-key / Authorization（および類似名）ヘッダの値は必ず "***" に伏せる。
/// レスポンスは BufferContent で読み切ってから記録するため、後段の SDK 処理にも影響しない。
/// 現在のセッション（SessionLog.Current）が無い呼び出しは記録しない。
/// ログ書き込みの失敗で API 呼び出し自体を失敗させない（ベストエフォート）。
/// </summary>
internal sealed class SessionLogPolicy : PipelinePolicy
{
    private const int MaxBodyChars = 200_000;

    /// <summary>これを超えるボディは JSON パース自体を諦め、文字列のまま切り詰める（病的な巨大ペイロード対策）。</summary>
    private const int MaxParseChars = 4_000_000;

    private static readonly HashSet<string> SecretHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "api-key",
        "Authorization",
        "x-api-key",
        "Ocp-Apim-Subscription-Key",
    };

    public override void Process(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        var session = SessionLog.Current;
        if (session is null)
        {
            ProcessNext(message, pipeline, currentIndex);
            return;
        }

        var requestBody = ReadRequestBody(message);
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            ProcessNext(message, pipeline, currentIndex);
            message.Response?.BufferContent(message.CancellationToken);
        }
        catch (Exception ex)
        {
            error = ex;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            TryAppend(session, message, requestBody, error, startedAt, stopwatch.Elapsed);
        }
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        var session = SessionLog.Current;
        if (session is null)
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
            return;
        }

        var requestBody = await ReadRequestBodyAsync(message).ConfigureAwait(false);
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
            if (message.Response is not null)
            {
                await message.Response.BufferContentAsync(message.CancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            error = ex;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            TryAppend(session, message, requestBody, error, startedAt, stopwatch.Elapsed);
        }
    }

    private static void TryAppend(
        SessionLog session, PipelineMessage message, string? requestBody, Exception? error,
        DateTimeOffset startedAt, TimeSpan duration)
    {
        try
        {
            var response = message.Response;
            var responseBody = error is null && response is not null
                ? response.Content.ToString()
                : null;

            var (instructionsChars, toolsChars, inputChars) = MeasureRequestParts(requestBody);
            // 圧縮検出用に、切り詰め前の生リクエストボディも併せて渡す
            session.Append(new SessionLogEntry(
                Timestamp: DateTimeOffset.Now,
                StartedAt: startedAt,
                DurationMilliseconds: duration.TotalMilliseconds,
                RequestChars: requestBody?.Length ?? 0,
                InstructionsChars: instructionsChars,
                ToolsChars: toolsChars,
                InputChars: inputChars,
                Session: session.SessionName,
                Method: message.Request.Method,
                Url: message.Request.Uri?.ToString() ?? string.Empty,
                RequestHeaders: SnapshotHeaders(message.Request.Headers),
                RequestBody: ToLogBody(requestBody),
                Status: response?.Status ?? 0,
                ReasonPhrase: response?.ReasonPhrase,
                ResponseHeaders: response is null
                    ? new Dictionary<string, string>()
                    : SnapshotHeaders(response.Headers),
                ResponseBody: ToLogBody(responseBody),
                Usage: ExtractUsage(responseBody),
                Error: error?.Message), requestBody);
        }
        catch
        {
            // ログ記録の失敗で呼び出し側を失敗させない
        }
    }

    private static async Task<string?> ReadRequestBodyAsync(PipelineMessage message)
    {
        var content = message.Request.Content;
        if (content is null)
        {
            return null;
        }
        using var stream = new MemoryStream();
        await content.WriteToAsync(stream, message.CancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string? ReadRequestBody(PipelineMessage message)
    {
        var content = message.Request.Content;
        if (content is null)
        {
            return null;
        }
        using var stream = new MemoryStream();
        content.WriteTo(stream, message.CancellationToken);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>ヘッダを記録用に複写する。秘密情報に当たる名前は値を伏せる。</summary>
    private static IReadOnlyDictionary<string, string> SnapshotHeaders(
        IEnumerable<KeyValuePair<string, string>> headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            result[name] = SecretHeaders.Contains(name) ? "***" : value;
        }
        return result;
    }

    /// <summary>
    /// ボディをログ用に変換する。JSON として解釈できれば構造のまま、できなければ文字列で残す。
    /// JsonElement はパース元の raw テキスト（\uXXXX エスケープ済み）をそのまま書き戻して
    /// しまうため、プレーンなオブジェクトグラフへ変換し、書き出し時に日本語がそのまま
    /// 残る形にする。上限を超えるボディは、読みやすい形へ再シリアライズしてから
    /// 切り詰めて文字列で残す。
    /// </summary>
    private static object? ToLogBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }
        if (body.Length > MaxParseChars)
        {
            return Truncate(body);
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var plain = JsonFormatting.ToPlainObject(document.RootElement);
            if (body.Length <= MaxBodyChars)
            {
                return plain;
            }
            var readable = JsonSerializer.Serialize(plain, JsonFormatting.ReadableOptions);
            return Truncate(readable);
        }
        catch (JsonException)
        {
            return body.Length > MaxBodyChars ? Truncate(body) : body;
        }
    }

    private static string Truncate(string text) => text[..MaxBodyChars] + "…(truncated)";

    /// <summary>
    /// リクエスト本文（Responses API 形式）から、指示文（instructions）／
    /// ツール定義（tools）／入力（input）の文字数を測る（Issue #42 の文脈内訳）。
    /// 本文全体を再シリアライズせず、該当プロパティの生 JSON の長さだけを見るため
    /// 軽い。解釈できない本文では全て 0 を返す（計測はベストエフォート）。
    /// </summary>
    private static (long Instructions, long Tools, long Input) MeasureRequestParts(
        string? requestBody)
    {
        if (string.IsNullOrEmpty(requestBody) || requestBody.Length > MaxParseChars)
        {
            return (0, 0, 0);
        }
        try
        {
            using var document = JsonDocument.Parse(requestBody);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (0, 0, 0);
            }
            long LengthOf(string name) =>
                root.TryGetProperty(name, out var value)
                    ? value.GetRawText().Length
                    : 0;
            return (LengthOf("instructions"), LengthOf("tools"), LengthOf("input"));
        }
        catch (JsonException)
        {
            return (0, 0, 0);
        }
    }

    /// <summary>レスポンスボディの usage（Responses API 形式）を取り出す。無ければ null。</summary>
    private static TokenUsage? ExtractUsage(string? responseBody)
    {
        if (string.IsNullOrEmpty(responseBody))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            long Get(string name) =>
                usage.TryGetProperty(name, out var value) && value.TryGetInt64(out var n) ? n : 0;
            // キャッシュ内訳は usage.input_tokens_details の下にある
            // （cached_tokens = キャッシュリード、cache_write_tokens = キャッシュライト）
            long cachedRead = 0, cacheWrite = 0;
            if (usage.TryGetProperty("input_tokens_details", out var details)
                && details.ValueKind == JsonValueKind.Object)
            {
                if (details.TryGetProperty("cached_tokens", out var cr) && cr.TryGetInt64(out var crn))
                {
                    cachedRead = crn;
                }
                if (details.TryGetProperty("cache_write_tokens", out var cw) && cw.TryGetInt64(out var cwn))
                {
                    cacheWrite = cwn;
                }
            }
            var result = new TokenUsage(
                Get("input_tokens"), Get("output_tokens"), Get("total_tokens"),
                cachedRead, cacheWrite).Normalized();
            return result.InputTokens == 0 && result.OutputTokens == 0 && result.TotalTokens == 0
                ? null
                : result;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
