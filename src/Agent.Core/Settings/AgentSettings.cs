namespace Agent.Core.Settings;

/// <summary>
/// アプリ設定。Azure の資格情報そのものは保持しない（Entra ID 本命／APIキーは環境変数等から）。
/// </summary>
public sealed class AgentSettings
{
    /// <summary>Azure OpenAI エンドポイント（プレースホルダ。実値は環境側で設定する）。</summary>
    public string AzureEndpoint { get; set; } = "https://<your-resource>.openai.azure.com/";

    /// <summary>
    /// Azure のデプロイ名。当面は GPT-6 Luna 系を想定したプレースホルダ。
    /// 計画立案が薄い場合は Sol 系などへ設定で差し替える。
    /// </summary>
    public string AzureDeploymentName { get; set; } = "gpt-6-luna";

    /// <summary>実際に使うエンドポイント。環境変数 AZURE_OPENAI_ENDPOINT があればそちらを優先する。</summary>
    public string ResolvedAzureEndpoint =>
        Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT") is { Length: > 0 } env
            ? env
            : AzureEndpoint;

    /// <summary>実際に使うデプロイ名。環境変数 AZURE_OPENAI_DEPLOYMENT があればそちらを優先する。</summary>
    public string ResolvedAzureDeploymentName =>
        Environment.GetEnvironmentVariable("AZURE_OPENAI_DEPLOYMENT") is { Length: > 0 } env
            ? env
            : AzureDeploymentName;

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

    /// <summary>スキルフォルダの場所。</summary>
    public string SkillsRoot { get; set; } = "skills";

    /// <summary>ツール台帳（tools.json）の場所。</summary>
    public string ToolsConfigPath { get; set; } = "config/tools.json";

    /// <summary>1サイクルの上限ステップ数（停止条件）。</summary>
    public int MaxStepsPerCycle { get; set; } = 20;

    /// <summary>ログオン時の自動起動（設定で選択）。</summary>
    public bool AutoStartOnLogon { get; set; }
}
