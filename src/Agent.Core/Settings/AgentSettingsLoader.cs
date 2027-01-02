using System.Collections.ObjectModel;

namespace Agent.Core.Settings;

/// <summary>環境変数、最初に見つかった .env、プロパティの順で起動時の設定を解決する。</summary>
public sealed class AgentSettingsLoader
{
    private readonly Func<string, string?> _environment;
    private readonly Func<string, string?> _file;
    internal string? SourcePath { get; }

    public AgentSettingsLoader()
    {
        _environment = Environment.GetEnvironmentVariable;
        _file = DotEnv.Get;
        SourcePath = DotEnv.SourcePath;
    }

    internal AgentSettingsLoader(IReadOnlyDictionary<string, string> environment, IEnumerable<string> paths)
    {
        _environment = name => environment.GetValueOrDefault(name);
        SourcePath = paths.FirstOrDefault(File.Exists);
        var file = SourcePath is null ? new Dictionary<string, string>() : DotEnv.Parse(SourcePath);
        _file = name => file.GetValueOrDefault(name);
    }

    public AgentSettings Load()
    {
        var settings = new AgentSettings(this);
        _ = settings.Model;
        _ = settings.Compaction;
        return settings;
    }

    internal string? Get(string name)
    {
        var value = _environment(name);
        return string.IsNullOrWhiteSpace(value) ? _file(name) : value;
    }

    internal ModelConnection ResolveModel(AgentSettings defaults)
    {
        var raw = Get("AGENT_MODEL_PROVIDER") ?? defaults.Provider;
        ModelProvider? provider = raw?.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "") switch
        {
            null or "" when string.IsNullOrWhiteSpace(raw) => ModelProvider.AzureOpenAi,
            "azure" or "azureopenai" => ModelProvider.AzureOpenAi,
            "meta" or "metamodelapi" or "modelapi" => ModelProvider.MetaModelApi,
            _ => null,
        };
        var version = Get("AZURE_OPENAI_API_VERSION") ?? defaults.AzureApiVersion;
        var query = MergePairs(defaults.AzureQueryParameters, Get("AZURE_OPENAI_QUERY"));
        if (version is { Length: > 0 })
            query["api-version"] = version;

        var azure = Get("AZURE_OPENAI_ENDPOINT") ?? defaults.AzureEndpoint;
        var deployment = Get("AZURE_OPENAI_DEPLOYMENT") ?? defaults.AzureDeploymentName;
        var meta = Get("META_MODEL_API_ENDPOINT") ?? defaults.MetaEndpoint;
        var model = Get("META_MODEL_API_MODEL") ?? defaults.MetaModel;
        var key = Get("MODEL_API_KEY");

        string? azureError = !ValidEndpoint(azure)
            ? "Azure OpenAI のエンドポイントが不正です。AZURE_OPENAI_ENDPOINT を確認してください。"
            : string.IsNullOrWhiteSpace(deployment)
                ? "Azure OpenAI のデプロイ名を AZURE_OPENAI_DEPLOYMENT に指定してください。"
                : null;
        string? metaError = string.IsNullOrWhiteSpace(key)
            ? "Meta Model API の API キーを MODEL_API_KEY に設定してください。"
            : string.IsNullOrWhiteSpace(model)
                ? "Meta Model API のモデル名を META_MODEL_API_MODEL に指定してください。"
                : !ValidEndpoint(meta)
                    ? "Meta Model API のエンドポイントが不正です。META_MODEL_API_ENDPOINT を確認してください。"
                    : null;

        return new ModelConnection
        {
            Provider = provider,
            AzureEndpoint = azure,
            AzureDeploymentName = deployment,
            AzureApiKey = Get("AZURE_OPENAI_API_KEY") ?? defaults.AzureApiKey,
            AzureApiVersion = version,
            AzureHeaders = MergePairs(defaults.AzureHeaders, Get("AZURE_OPENAI_HEADERS")).AsReadOnly(),
            AzureQueryParameters = query.AsReadOnly(),
            MetaEndpoint = meta,
            MetaModel = model,
            MetaApiKey = key,
            HasAzureConfiguration = azureError is null,
            HasMetaConfiguration = metaError is null,
            Error = provider switch
            {
                ModelProvider.AzureOpenAi when azure is AgentSettings.PlaceholderEndpoint or "<unset>" => null,
                ModelProvider.AzureOpenAi => azureError,
                ModelProvider.MetaModelApi => metaError,
                _ => "AGENT_MODEL_PROVIDER に azure または meta を指定してください。",
            },
        };
    }

    private static bool ValidEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
        && !endpoint.Contains('<') && !endpoint.Contains('>');

    private static Dictionary<string, string> MergePairs(
        Dictionary<string, string> basePairs, string? serializedPairs)
    {
        var merged = new Dictionary<string, string>(basePairs, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(serializedPairs))
        {
            return merged;
        }
        foreach (var part in serializedPairs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }
            var name = part[..separator].Trim();
            if (name.Length > 0)
            {
                merged[name] = part[(separator + 1)..].Trim();
            }
        }
        return merged;
    }

    internal CompactionSettings ResolveCompaction(AgentSettings defaults)
    {
        var warnings = new List<string>();
        int Read(string key, int fallback, int standard)
        {
            var raw = Get(key);
            var value = fallback;
            if (raw != null && !int.TryParse(raw, out value))
            {
                warnings.Add($"{key} が整数範囲外または整数形式ではないためプロパティ値を使用します。");
                value = fallback;
            }
            if (value > 0)
                return value;
            warnings.Add($"{key} が 0 以下のため既定値を使用します。");
            return standard;
        }

        var trigger = Read("AGENT_PLANNER_COMPACT_TRIGGER_TOKENS",
            defaults.PlannerCompactionTriggerTokens, AgentSettings.DefaultPlannerCompactionTriggerTokens);
        var target = Read("AGENT_PLANNER_COMPACT_TARGET_TOKENS",
            defaults.PlannerCompactionTargetTokens, AgentSettings.DefaultPlannerCompactionTargetTokens);
        // 従来の実行順を維持し、下限適用前のトリガーを基準に半減する。
        if (target >= trigger)
        {
            warnings.Add("圧縮ターゲットがトリガー以上のためトリガーの半分に調整しました。");
            target = trigger / 2;
        }
        if (trigger < 10)
            warnings.Add("圧縮トリガーを下限の 10 に調整しました。");
        if (target < 5)
            warnings.Add("圧縮ターゲットを下限の 5 に調整しました。");
        return new(Math.Max(10, trigger), Math.Max(5, target), warnings.AsReadOnly());
    }
}

public sealed record CompactionSettings(int TriggerTokens, int TargetTokens, IReadOnlyList<string> Warnings);

/// <summary>秘密を含むため ToString でプロパティを列挙しない。</summary>
public sealed class ModelConnection
{
    internal ModelConnection() { }
    public ModelProvider? Provider { get; internal init; }
    public string? Error { get; internal init; }
    public bool HasAzureConfiguration { get; internal init; }
    public bool HasMetaConfiguration { get; internal init; }
    public bool IsConfigured => Provider == ModelProvider.MetaModelApi
        ? HasMetaConfiguration : Provider == ModelProvider.AzureOpenAi && HasAzureConfiguration;
    public string Name => Provider == ModelProvider.MetaModelApi ? MetaModel ?? "" : AzureDeploymentName;
    public string AzureEndpoint { get; internal init; } = "";
    public string AzureDeploymentName { get; internal init; } = "";
    public string? AzureApiKey { get; internal init; }
    public string? AzureApiVersion { get; internal init; }
    public IReadOnlyDictionary<string, string> AzureHeaders { get; internal init; } = ReadOnlyDictionary<string, string>.Empty;
    public IReadOnlyDictionary<string, string> AzureQueryParameters { get; internal init; } = ReadOnlyDictionary<string, string>.Empty;
    public string MetaEndpoint { get; internal init; } = "";
    public string? MetaModel { get; internal init; }
    public string? MetaApiKey { get; internal init; }
}
