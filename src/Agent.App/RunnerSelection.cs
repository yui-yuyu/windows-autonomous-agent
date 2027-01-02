using Agent.Core.Settings;

namespace Agent.App;

internal sealed record RunnerSelection(bool UseMaf, string DisplayName)
{
    public static RunnerSelection From(AgentSettings settings)
    {
        if (!settings.HasModelConfiguration)
        {
            // Azure 未設定は通常のダミー起動。明示的な設定の誤りは画面に残す。
            return new(false, settings.ModelConfigurationError is { } error
                ? $"ダミー（設定エラー: {error}）"
                : "ダミー");
        }

        return new(true, settings.ResolvedModelProvider == ModelProvider.MetaModelApi
            ? $"MAF（Meta Model API / {settings.ResolvedMetaModel}）"
            : "MAF（Azure OpenAI）");
    }
}
