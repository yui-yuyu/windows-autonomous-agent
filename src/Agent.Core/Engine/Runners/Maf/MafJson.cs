using System.Text.Json;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>LLM応答（JSON）の取り出しとパースの共通部品。</summary>
internal static class MafJson
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        // 非 nullable の項目への明示的な null はパース失敗にする。配列要素は各応答側で検証する。
        RespectNullableAnnotations = true,
    };

    /// <summary>LLM応答からJSON部分を取り出してパースする。失敗したら null。</summary>
    internal static T? Parse<T>(string text) where T : class
    {
        var json = ExtractJson(text);
        if (json is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractJson(string text)
    {
        var start = text.IndexOfAny(new[] { '{', '[' });
        var end = Math.Max(text.LastIndexOf('}'), text.LastIndexOf(']'));
        return start < 0 || end <= start ? null : text[start..(end + 1)];
    }

    internal static string Truncate(string text) =>
        text.Length <= 200 ? text : text[..200] + "…";
}
