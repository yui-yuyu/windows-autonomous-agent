namespace Agent.Core.Settings;

/// <summary>
/// アプリ設定。Azure の資格情報そのものはコードに保持しない。
/// 接続まわりの値は「実環境変数 > .env ファイル > このクラスのプロパティ」の優先順位で解決する。
/// なお .env はアプリ起動時にプロセス環境変数へも適用される（DotEnv.ApplyToProcessEnvironment、
/// 実環境変数は上書きしない）ため、本クラスが環境変数経由で引く値とも矛盾しない。
/// 対象の環境変数: AZURE_OPENAI_ENDPOINT / AZURE_OPENAI_DEPLOYMENT / AZURE_OPENAI_API_KEY /
/// AZURE_OPENAI_API_VERSION / AZURE_OPENAI_HEADERS / AZURE_OPENAI_QUERY。
/// .env の探索順は DotEnv を参照。キー等の値をログに出してはいけない。
/// </summary>
public sealed class AgentSettings
{
    public AgentSettings()
    {
        // 初期化時に .env を読み、未設定の項目を補えるようにする
        DotEnv.EnsureLoaded();
    }

    /// <summary>Azure OpenAI エンドポイント（プレースホルダ。実値は環境側で設定する）。</summary>
    public string AzureEndpoint { get; set; } = "https://<your-resource>.openai.azure.com/";

    /// <summary>
    /// Azure のデプロイ名。当面は GPT-6 Luna 系を想定したプレースホルダ。
    /// 計画立案が薄い場合は Sol 系などへ設定で差し替える。
    /// </summary>
    public string AzureDeploymentName { get; set; } = "gpt-6-luna";

    /// <summary>APIキー（直接指定する場合のみ。通常は環境変数／.env から与える）。</summary>
    public string? AzureApiKey { get; set; }

    /// <summary>クエリパラメータ api-version の値（直接指定する場合のみ）。</summary>
    public string? AzureApiVersion { get; set; }

    /// <summary>リクエストへ付与する追加ヘッダ（直接指定する場合のみ）。</summary>
    public Dictionary<string, string> AzureHeaders { get; set; } = new();

    /// <summary>リクエストへ付与する追加クエリパラメータ（直接指定する場合のみ）。</summary>
    public Dictionary<string, string> AzureQueryParameters { get; set; } = new();

    /// <summary>
    /// 実際に使うエンドポイント。環境変数／.env があればそちらを優先する。
    /// 解決した値のパスが空（素のエンドポイント）の場合は openai/v1/ を補完する。
    /// Responses API の宛先は {endpoint}/openai/v1/responses であり、素の
    /// エンドポイントのままだと SDK が {endpoint}/responses へ投げて 404 になるため。
    /// 既にパスが入っている場合（補完済み、ゲートウェイ配下のパス指定など）は変更しない。
    /// </summary>
    public string ResolvedAzureEndpoint =>
        NormalizeAzureEndpoint(GetConfiguredValue("AZURE_OPENAI_ENDPOINT") ?? AzureEndpoint);

    /// <summary>
    /// エンドポイントのパスが空または "/" のときだけ末尾に openai/v1/ を補う。
    /// URI として解釈できない値や、パスが既にある値はそのまま返す。
    /// </summary>
    private static string NormalizeAzureEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return endpoint;
        }
        if (uri.AbsolutePath is { Length: > 0 } and not "/")
        {
            return endpoint;
        }
        return endpoint.TrimEnd('/') + "/openai/v1/";
    }

    /// <summary>実際に使うデプロイ名。環境変数／.env があればそちらを優先する。</summary>
    public string ResolvedAzureDeploymentName =>
        GetConfiguredValue("AZURE_OPENAI_DEPLOYMENT") ?? AzureDeploymentName;

    /// <summary>実際に使うAPIキー。環境変数／.env があればそちらを優先する。</summary>
    public string? ResolvedAzureApiKey =>
        GetConfiguredValue("AZURE_OPENAI_API_KEY") ?? AzureApiKey;

    /// <summary>実際に使う api-version。環境変数／.env があればそちらを優先する。</summary>
    public string? ResolvedAzureApiVersion =>
        GetConfiguredValue("AZURE_OPENAI_API_VERSION") ?? AzureApiVersion;

    /// <summary>
    /// 実際に付与するヘッダ。プロパティ指定に環境変数 AZURE_OPENAI_HEADERS
    /// （Name=Value;Name2=Value2 形式）を上書きマージする。
    /// </summary>
    public IReadOnlyDictionary<string, string> ResolvedAzureHeaders =>
        MergePairs(AzureHeaders, GetConfiguredValue("AZURE_OPENAI_HEADERS"));

    /// <summary>
    /// 実際に付与するクエリパラメータ。プロパティ指定に環境変数 AZURE_OPENAI_QUERY
    /// （同形式）を上書きマージし、最後に api-version（ResolvedAzureApiVersion）を反映する。
    /// </summary>
    public IReadOnlyDictionary<string, string> ResolvedAzureQueryParameters
    {
        get
        {
            var merged = MergePairs(AzureQueryParameters, GetConfiguredValue("AZURE_OPENAI_QUERY"));
            if (ResolvedAzureApiVersion is { Length: > 0 } version)
            {
                merged["api-version"] = version;
            }
            return merged;
        }
    }

    /// <summary>実環境変数 > .env の順で値を引く（どちらも無ければ null）。</summary>
    private static string? GetConfiguredValue(string name)
    {
        var env = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(env) ? DotEnv.Get(name) : env;
    }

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

    /// <summary>
    /// Azure 接続に使える設定が揃っているか（プレースホルダのままなら false）。
    /// App はこれを見て MafAgentRunner と DummyAgentRunner を切り替える。
    /// </summary>
    public bool HasAzureConfiguration =>
        !string.IsNullOrWhiteSpace(ResolvedAzureEndpoint)
        && !ResolvedAzureEndpoint.Contains('<')
        && Uri.TryCreate(ResolvedAzureEndpoint, UriKind.Absolute, out _)
        && !string.IsNullOrWhiteSpace(ResolvedAzureDeploymentName);

    /// <summary>ファイルツールの作業ルート。</summary>
    public string WorkRoot { get; set; } = string.Empty;

    /// <summary>状態ファイルの保存先。既定は %AppData%/WindowsAutonomousAgent/state.json。</summary>
    public string StateFilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsAutonomousAgent", "state.json");

    /// <summary>セッションログの保存先。既定は %AppData%/WindowsAutonomousAgent/logs。</summary>
    public string LogDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsAutonomousAgent", "logs");

    /// <summary>スキルフォルダの場所。</summary>
    public string SkillsRoot { get; set; } = "skills";

    /// <summary>ツール台帳（tools.json）の場所。</summary>
    public string ToolsConfigPath { get; set; } = "config/tools.json";

    /// <summary>1サイクルの上限ステップ数（停止条件）。</summary>
    public int MaxStepsPerCycle { get; set; } = 20;

    /// <summary>ログオン時の自動起動（設定で選択）。</summary>
    public bool AutoStartOnLogon { get; set; }
}
