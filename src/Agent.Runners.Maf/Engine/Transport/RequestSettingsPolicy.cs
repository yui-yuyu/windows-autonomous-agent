using System.ClientModel.Primitives;

namespace Agent.Core.Engine.Transport;

/// <summary>
/// Azure OpenAI へのリクエストに、設定されたヘッダとクエリパラメータを付与するパイプラインポリシー。
/// PipelinePosition.BeforeTransport で差し込むため、SDK 自身が付けたクエリ（api-version 等）を
/// 見たうえでキー単位に置換でき、二重付与にならない。ヘッダも Set で単一化する。
/// 値そのもの（キー等）をログに出してはいけない。
/// </summary>
internal sealed class RequestSettingsPolicy : PipelinePolicy
{
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly IReadOnlyDictionary<string, string> _queryParameters;

    public RequestSettingsPolicy(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> queryParameters)
    {
        _headers = headers;
        _queryParameters = queryParameters;
    }

    public override void Process(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        ProcessNext(message, pipeline, currentIndex);
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
    }

    private void Apply(PipelineMessage message)
    {
        var request = message.Request;
        foreach (var (name, value) in _headers)
        {
            request.Headers.Set(name, value);
        }

        if (_queryParameters.Count == 0 || request.Uri is null)
        {
            return;
        }
        var query = ParseQuery(request.Uri.Query);
        foreach (var (name, value) in _queryParameters)
        {
            // 既存の同名パラメータは置換する（api-version の二重付与防止）
            query[name] = value;
        }
        var builder = new UriBuilder(request.Uri)
        {
            Query = string.Join("&", query.Select(p =>
                $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}")),
        };
        request.Uri = builder.Uri;
    }

    private static Dictionary<string, string> ParseQuery(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in queryString.TrimStart('?')
                     .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator < 0)
            {
                result[Uri.UnescapeDataString(part)] = string.Empty;
            }
            else
            {
                result[Uri.UnescapeDataString(part[..separator])] =
                    Uri.UnescapeDataString(part[(separator + 1)..]);
            }
        }
        return result;
    }
}
