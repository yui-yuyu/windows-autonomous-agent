using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agent.Core.Engine.Serialization;

/// <summary>
/// 自前で書き出す JSON を「人がそのまま読める形」にするための共通部品。
/// 既定エンコーダは日本語などを \uXXXX にエスケープするため、書き込みには
/// UnsafeRelaxedJsonEscaping を使う。
/// また JsonElement / JsonNode は、パース元の raw テキストをそのまま書き戻す
/// 性質があり、オプションのエンコーダが効かない。値を CLR オブジェクトや
/// 新規ノードへ作り替えてから書き出すことで、エンコーダが効く形にする。
/// </summary>
internal static class JsonFormatting
{
    /// <summary>日本語をエスケープせずそのまま書くための共通オプション。</summary>
    public static readonly JsonSerializerOptions ReadableOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>JsonElement をプレーンなオブジェクトグラフへ変換する（セッションログ埋め込み用）。</summary>
    public static object? ToPlainObject(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var dict = new Dictionary<string, object?>();
                foreach (var property in element.EnumerateObject())
                {
                    dict[property.Name] = ToPlainObject(property.Value);
                }
                return dict;
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(ToPlainObject).ToList();
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return element.TryGetInt64(out var integer)
                    ? integer
                    : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    /// <summary>
    /// JsonElement を、値を保持した新規 JsonNode へ作り替える（セッションファイル用）。
    /// 作り替えたノードは書き出し時にエンコーダが効くため、日本語がそのまま書かれる。
    /// </summary>
    public static JsonNode? ToFreshNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                {
                    obj[property.Name] = ToFreshNode(property.Value);
                }
                return obj;
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                {
                    array.Add(ToFreshNode(item));
                }
                return array;
            case JsonValueKind.String:
                return JsonValue.Create(element.GetString());
            case JsonValueKind.Number:
                return element.TryGetInt64(out var integer)
                    ? JsonValue.Create(integer)
                    : JsonValue.Create(element.GetDouble());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            default:
                return null;
        }
    }
}
