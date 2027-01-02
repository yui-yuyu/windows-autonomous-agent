using Agent.App;
using Agent.Core.Settings;

namespace Agent.Tests;

// .env や開発機の設定に左右されないよう、選択に使う環境変数だけを一時的に固定する。
[CollectionDefinition(nameof(RunnerSelectionTests), DisableParallelization = true)]
public class RunnerSelectionCollection;

[Collection(nameof(RunnerSelectionTests))]
public class RunnerSelectionTests
{
    [Theory]
    [InlineData("azure", "<unset>", "https://example.org", false, "ダミー")]
    [InlineData("azure", "https://example.org", "https://example.org", true, "MAF（Azure OpenAI）")]
    [InlineData("meta", "<unset>", "https://example.org", true, "MAF（Meta Model API / test-model）")]
    [InlineData("meta", "https://example.org", "invalid", false, null)]
    [InlineData("unknown", "https://example.org", "https://example.org", false, null)]
    public void SelectsRunnerAndDisplayName(
        string provider, string azureEndpoint, string metaEndpoint, bool useMaf, string? expected)
    {
        var values = new Dictionary<string, string>
        {
            ["AGENT_MODEL_PROVIDER"] = provider,
            ["AZURE_OPENAI_ENDPOINT"] = azureEndpoint,
            ["AZURE_OPENAI_DEPLOYMENT"] = "test",
            ["META_MODEL_API_ENDPOINT"] = metaEndpoint,
            ["META_MODEL_API_MODEL"] = "test-model",
            ["MODEL_API_KEY"] = "test",
        };
        var previous = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in values)
                Environment.SetEnvironmentVariable(key, value);

            var settings = new AgentSettings();
            var selection = RunnerSelection.From(settings);
            Assert.Equal(useMaf, selection.UseMaf);
            if (expected is null)
            {
                Assert.NotNull(settings.ModelConfigurationError);
                expected = $"ダミー（設定エラー: {settings.ModelConfigurationError}）";
            }
            Assert.Equal(expected, selection.DisplayName);
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
