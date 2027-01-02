using Agent.App;
using Agent.Core.Settings;

namespace Agent.Tests;

public class RunnerSelectionTests
{
    [Theory]
    [InlineData("azure", AgentSettings.PlaceholderEndpoint, "ダミー")]
    [InlineData("azure", "<unset>", "ダミー")]
    [InlineData("azure", "https://example.org", "MAF（Azure OpenAI）")]
    [InlineData("azure", "invalid-secret", null)]
    [InlineData("azure", "file:///secret", null)]
    [InlineData("meta", "https://example.org", "MAF（Meta Model API / test-model）")]
    [InlineData("meta", "invalid-secret", null)]
    [InlineData("meta", "https://example.org", null, "MODEL_API_KEY")]
    [InlineData("meta", "https://example.org", null, "META_MODEL_API_MODEL")]
    [InlineData("unknown-secret", "https://example.org", null)]
    public void SelectsRunnerAndDisplayName(
        string provider, string endpoint, string? expected, string? missing = null)
    {
        var values = new Dictionary<string, string>
        {
            ["AGENT_MODEL_PROVIDER"] = provider,
            ["AZURE_OPENAI_ENDPOINT"] = endpoint,
            ["AZURE_OPENAI_API_KEY"] = "azure-secret",
            ["AZURE_OPENAI_HEADERS"] = "x-token=header-secret",
            ["AZURE_OPENAI_QUERY"] = "api-key=query-secret",
            ["META_MODEL_API_ENDPOINT"] = endpoint,
            ["META_MODEL_API_MODEL"] = "test-model",
            ["MODEL_API_KEY"] = "meta-secret",
        };
        if (missing != null)
            values.Remove(missing);

        var settings = new AgentSettingsLoader(values, []).Load();
        var selection = RunnerSelection.From(settings);
        var report = SettingsReport.Build(settings, selection.DisplayName, []);
        Assert.Equal(expected?.StartsWith("MAF") == true, selection.UseMaf);
        Assert.Equal(selection.UseMaf, settings.Model.IsConfigured);
        if (expected is null)
        {
            var error = Assert.IsType<string>(settings.ModelConfigurationError);
            if (missing != null)
                Assert.Contains(missing, error);
            expected = $"ダミー（設定エラー: {error}）";
            Assert.Contains($"{Environment.NewLine}設定エラー: {error}", report);
        }
        else
        {
            Assert.Null(settings.ModelConfigurationError);
        }
        Assert.Equal(expected, selection.DisplayName);
        Assert.Contains($"ランナー: {expected}", report);
        Assert.DoesNotContain("-secret", report);
    }

    [Theory]
    [InlineData("1", "1", 10, 5)]
    [InlineData("5", "100", 10, 5)]
    [InlineData("5000", "2000", 5000, 2000, false)]
    [InlineData("100", "100", 100, 50)]
    [InlineData("100", "1", 100, 5)]
    [InlineData("-1", "0", 200000, 100000)]
    [InlineData("bad-secret", "2147483648", 200000, 100000)]
    [InlineData("2147483647", "2147483646", int.MaxValue, int.MaxValue - 1, false)]
    public void CompactionMatchesReport(string trigger, string target, int start, int stop, bool corrected = true)
    {
        var settings = new AgentSettingsLoader(new Dictionary<string, string>
        {
            ["AGENT_PLANNER_COMPACT_TRIGGER_TOKENS"] = trigger,
            ["AGENT_PLANNER_COMPACT_TARGET_TOKENS"] = target,
        }, []).Load();
        var report = SettingsReport.Build(settings, RunnerSelection.From(settings).DisplayName, []);
        Assert.Equal(start, settings.Compaction.TriggerTokens);
        Assert.Equal(stop, settings.Compaction.TargetTokens);
        Assert.Contains($"トリガー {start:N0} / ターゲット {stop:N0}", report);
        Assert.Equal(corrected, settings.Compaction.Warnings.Count > 0);
        Assert.All(settings.Compaction.Warnings, warning => Assert.Contains(warning, report));
        Assert.DoesNotContain("bad-secret", report);
    }

    [Fact]
    public void OnlyRestartPicksUpChangedInputs()
    {
        var values = new Dictionary<string, string>
        {
            ["AGENT_MODEL_PROVIDER"] = "azure",
            ["AZURE_OPENAI_ENDPOINT"] = "https://first.example/",
            ["AZURE_OPENAI_DEPLOYMENT"] = "first",
            ["AGENT_PLANNER_COMPACT_TRIGGER_TOKENS"] = "30",
        };
        var loader = new AgentSettingsLoader(values, []);
        var settings = loader.Load();
        var initial = RunnerSelection.From(settings);
        values["AGENT_MODEL_PROVIDER"] = "meta";
        values["AZURE_OPENAI_ENDPOINT"] = "https://changed.example/";
        values["AZURE_OPENAI_DEPLOYMENT"] = "changed";
        values["MODEL_API_KEY"] = "api-secret";
        values["META_MODEL_API_MODEL"] = "second";
        values["META_MODEL_API_ENDPOINT"] = "https://second.example/";
        values["AGENT_PLANNER_COMPACT_TRIGGER_TOKENS"] = "50";
        settings.AzureHeaders["new"] = "changed";

        Assert.Equal(initial, RunnerSelection.From(settings));
        Assert.Equal("first", settings.Model.Name);
        Assert.Equal("https://first.example/", settings.Model.AzureEndpoint);
        Assert.Empty(settings.Model.AzureHeaders);
        var report = SettingsReport.Build(settings, initial.DisplayName, []);
        Assert.Contains("プロバイダ: Azure OpenAI", report);
        Assert.Contains("デプロイ名: first", report);
        Assert.Contains("https://first.example/", report);
        Assert.Contains("トリガー 30", report);
        Assert.DoesNotContain("changed", report);

        var next = loader.Load();
        Assert.Equal("second", next.Model.Name);
        Assert.Equal("https://second.example/", next.Model.MetaEndpoint);
        var updated = SettingsReport.Build(next, RunnerSelection.From(next).DisplayName, []);
        Assert.Contains("ランナー: MAF（Meta Model API / second）", updated);
        Assert.Contains("https://second.example/", updated);
        Assert.Contains("トリガー 50", updated);
    }

    [Fact]
    public void EnvironmentOverridesFirstExistingFileAndDefaults()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var first = Path.Combine(folder.FullName, "first");
            var other = Path.Combine(folder.FullName, "other");
            File.WriteAllText(first, "AZURE_OPENAI_ENDPOINT=https://first.example/\nAZURE_OPENAI_DEPLOYMENT=file");
            File.WriteAllText(other, "AZURE_OPENAI_API_KEY=unused");
            var values = new Dictionary<string, string> { ["AZURE_OPENAI_DEPLOYMENT"] = "env" };
            var settings = new AgentSettingsLoader(values, [first + ".missing", first, other]).Load();
            Assert.Equal(first, settings.DotEnvPath);
            Assert.Equal("env", settings.Model.Name);
            Assert.Equal("https://first.example/", settings.Model.AzureEndpoint);
            Assert.Null(settings.Model.AzureApiKey);
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
