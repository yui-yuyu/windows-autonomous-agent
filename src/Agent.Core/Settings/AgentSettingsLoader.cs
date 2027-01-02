using System.Collections.ObjectModel;

namespace Agent.Core.Settings;

/// <summary>環境変数、最初に見つかった .env、プロパティの順で起動時の設定を解決する。</summary>
public sealed class AgentSettingsLoader
{
    private readonly Func<string, string?> _environment;
    private readonly string[]? _paths;

    internal SettingsDirectories Directories { get; } = new(
        AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    public AgentSettingsLoader()
    {
        _environment = Environment.GetEnvironmentVariable;
    }

    internal AgentSettingsLoader(IReadOnlyDictionary<string, string> environment,
        IEnumerable<string> paths, SettingsDirectories? directories = null)
    {
        Directories = directories ?? Directories;
        _environment = name => environment.GetValueOrDefault(name);
        _paths = paths.ToArray();
    }

    public AgentSettings Load()
    {
        var settings = new AgentSettings(this);
        _ = settings.Runtime;
        return settings;
    }

    internal RuntimeSettings Resolve(AgentSettings defaults)
    {
        var path = _paths is null ? DotEnv.SourcePath : _paths.FirstOrDefault(File.Exists);
        var file = _paths is not null && path is not null ? DotEnv.Parse(path) : null;
        string? FileValue(string name) => _paths is null ? DotEnv.Get(name) : file?.GetValueOrDefault(name);
        string? Variable(string name) => _environment(name) ?? FileValue(name);
        string? Get(string name)
        {
            var value = _environment(name);
            return string.IsNullOrWhiteSpace(value) ? FileValue(name) : value;
        }

        string Root(string key, string property, string fallback)
        {
            var value = Get(key);
            if (string.IsNullOrWhiteSpace(value)) value = property;
            return string.IsNullOrWhiteSpace(value)
                ? Directories.DataPath(fallback)
                : Path.GetFullPath(PathExpansion.Expand(value, out _, Variable));
        }

        int Limit(string key, int fallback) =>
            Math.Max(0, int.TryParse(Get(key), out var parsed) ? parsed : fallback);

        var effort = NormalizeReasoningEffort(Get("AGENT_REASONING_EFFORT") ?? defaults.ReasoningEffort)
            ?? AgentSettings.DefaultReasoningEffort;
        string Role(string role, string? property) =>
            NormalizeReasoningEffort(Get("AGENT_REASONING_EFFORT_" + role) ?? property) ?? effort;

        var skills = PathExpansion.Expand(defaults.SkillsRoot, out _, Variable);
        return new RuntimeSettings(
            path, ResolveModel(defaults, Get), ResolveCompaction(defaults, Get),
            WorkFolders.LoadFrom(Directories.FindFolders(),
                Root("AGENT_WORK_ROOT", defaults.WorkRoot, "work"), Variable),
            FrontPersona.LoadFrom(Directories.FindPersona()),
            new StorageSettings(
                Root("AGENT_FRAMEWORKS_ROOT", defaults.FrameworksRoot, "frameworks"),
                Root("AGENT_KNOWLEDGE_ROOT", defaults.KnowledgeRoot, "knowledge"),
                Path.GetFullPath(Path.Combine(Directories.BaseDirectory, skills))),
            new LoopSettings(
                Limit("AGENT_MAX_FEASIBILITY_ROUNDS", defaults.MaxFeasibilityRounds),
                Limit("AGENT_STAGNATION_CYCLE_LIMIT", defaults.StagnationCycleLimit)),
            new ReasoningSettings(effort,
                Role("PLANNER", defaults.ReasoningEffortPlanner),
                Role("WORKER", defaults.ReasoningEffortWorker),
                Role("VERIFY", defaults.ReasoningEffortVerify),
                Role("FRONT", defaults.ReasoningEffortFront)));
    }

    /// <summary>
    /// 推論 effort の表記を正規化する。extra-high / extra_high / x-high 等の表記ゆれは
    /// xhigh に寄せる。解釈できない値（null・空・未知の語）は null を返し、
    /// 呼び出し側でフォールバックさせる。
    /// </summary>
    private static string? NormalizeReasoningEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var key = value.Trim().ToLowerInvariant()
            .Replace("-", string.Empty)
            .Replace("_", string.Empty)
            .Replace(" ", string.Empty);
        return key switch
        {
            "none" => "none",
            "minimal" => "minimal",
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            "xhigh" or "extrahigh" => "xhigh",
            _ => null,
        };
    }

    private static ModelConnection ResolveModel(AgentSettings defaults, Func<string, string?> get)
    {
        var raw = get("AGENT_MODEL_PROVIDER") ?? defaults.Provider;
        ModelProvider? provider = raw?.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "") switch
        {
            null or "" when string.IsNullOrWhiteSpace(raw) => ModelProvider.AzureOpenAi,
            "azure" or "azureopenai" => ModelProvider.AzureOpenAi,
            "meta" or "metamodelapi" or "modelapi" => ModelProvider.MetaModelApi,
            _ => null,
        };
        var version = get("AZURE_OPENAI_API_VERSION") ?? defaults.AzureApiVersion;
        var query = MergePairs(defaults.AzureQueryParameters, get("AZURE_OPENAI_QUERY"));
        if (version is { Length: > 0 })
            query["api-version"] = version;

        var azure = get("AZURE_OPENAI_ENDPOINT") ?? defaults.AzureEndpoint;
        var deployment = get("AZURE_OPENAI_DEPLOYMENT") ?? defaults.AzureDeploymentName;
        var meta = get("META_MODEL_API_ENDPOINT") ?? defaults.MetaEndpoint;
        var model = get("META_MODEL_API_MODEL") ?? defaults.MetaModel;
        var key = get("MODEL_API_KEY");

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
            AzureApiKey = get("AZURE_OPENAI_API_KEY") ?? defaults.AzureApiKey,
            AzureApiVersion = version,
            AzureHeaders = MergePairs(defaults.AzureHeaders, get("AZURE_OPENAI_HEADERS")).AsReadOnly(),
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

    private static CompactionSettings ResolveCompaction(AgentSettings defaults, Func<string, string?> get)
    {
        var warnings = new List<string>();
        int Read(string key, int fallback, int standard)
        {
            var raw = get(key);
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

internal sealed record RuntimeSettings(
    string? DotEnvPath, ModelConnection Model, CompactionSettings Compaction, WorkFoldersConfig Folders,
    FrontPersonaConfig Persona, StorageSettings Storage, LoopSettings Loop, ReasoningSettings Reasoning);

internal sealed record StorageSettings(string FrameworksRoot, string KnowledgeRoot, string SkillsRoot);
internal sealed record LoopSettings(int MaxFeasibilityRounds, int StagnationCycleLimit);
internal sealed record ReasoningSettings(string Default, string Planner, string Worker, string Verify, string Front);
