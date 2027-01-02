using Agent.Core.Settings;

namespace Agent.Tests;

public sealed class RuntimeSettingsTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    public void Dispose() => _temp.Delete(recursive: true);

    [Fact]
    public void MissingFolderWarningDoesNotExposeExpandedSecret()
    {
        var dirs = new SettingsDirectories(_temp.FullName, _temp.FullName);
        WorkFolders.Save(Path.Combine(_temp.FullName, WorkFolders.FileName),
            [new(Path.Combine(_temp.FullName, "%MODEL_API_KEY%"), WorkFolderMode.ReadOnly)]);
        var settings = new AgentSettingsLoader(
            new Dictionary<string, string> { ["MODEL_API_KEY"] = "test-secret" }, [], dirs).Load();

        Assert.Contains("%MODEL_API_KEY%", Assert.Single(settings.ResolvedWorkFolders.Warnings));
        Assert.DoesNotContain("test-secret", SettingsReport.Build(settings, "Dummy", []));
    }

    [Fact]
    public void FirstReportAndExecutionUseStartupValuesUntilReload()
    {
        var exe = Directory.CreateDirectory(Path.Combine(_temp.FullName, "exe")).FullName;
        var dirs = new SettingsDirectories(exe, _temp.FullName);
        var env = Path.Combine(exe, ".env");
        File.WriteAllText(env, "AGENT_KNOWLEDGE_ROOT=%ROOT%/notes\nAGENT_REASONING_EFFORT=low");
        var values = new Dictionary<string, string>
        {
            ["ROOT"] = _temp.FullName,
            ["AGENT_FRAMEWORKS_ROOT"] = "%ROOT%/projects",
            ["AGENT_WORK_ROOT"] = exe,
            ["AGENT_STAGNATION_CYCLE_LIMIT"] = "7",
            ["AGENT_MAX_FEASIBILITY_ROUNDS"] = "-1",
            ["AGENT_REASONING_EFFORT_FRONT"] = "extra-high",
        };
        var loader = new AgentSettingsLoader(values, [env], dirs);
        var folders = Path.Combine(exe, WorkFolders.FileName);
        WorkFolders.Save(folders, [new("%ROOT%", WorkFolderMode.ReadOnly)]);
        var settings = loader.Load();

        // 初回参照よりも前に入力を変える。遅延読み込みのままではここで差が出る。
        File.Delete(folders);
        FrontPersona.Save(Path.Combine(exe, FrontPersona.FileName), "次の人格");
        File.WriteAllText(env, "AGENT_KNOWLEDGE_ROOT=%ROOT%/new\nAGENT_REASONING_EFFORT=medium");
        values["ROOT"] = exe;
        values["AGENT_STAGNATION_CYCLE_LIMIT"] = "bad";
        values["AGENT_MAX_FEASIBILITY_ROUNDS"] = "4";
        values.Remove("AGENT_REASONING_EFFORT_FRONT");

        var report = SettingsReport.Build(settings, "Dummy", []);
        Assert.Equal(_temp.FullName, settings.ResolvedWorkRoot);
        Assert.Contains(settings.ResolvedWorkFolders.Primary.Describe(), report);
        Assert.Contains(settings.ResolvedWorkFolders.Primary.Describe(), settings.ResolvedWorkFolders.PromptLine());
        Assert.True(settings.ResolvedFrontPersona.IsDefault);
        Assert.Equal(Path.Combine(_temp.FullName, "projects"), settings.ResolvedFrameworksRoot);
        Assert.Equal(Path.Combine(_temp.FullName, "notes"), settings.ResolvedKnowledgeRoot);
        Assert.Equal(Path.Combine(exe, "skills"), settings.ResolvedSkillsRoot);
        Assert.Contains(settings.ResolvedFrameworksRoot, report);
        Assert.Contains(settings.ResolvedKnowledgeRoot, report);
        Assert.Contains(dirs.DataPath("logs"), report);
        Assert.Contains(dirs.DataPath("sessions"), settings.PlannerSessionFilePathFor("abc"));
        Assert.Equal(7, settings.ResolvedStagnationCycleLimit);
        Assert.Equal(0, settings.ResolvedMaxFeasibilityRounds);
        Assert.Contains("停滞検知の閾値: 7", report);
        Assert.Contains("実現可能性の往復上限: 0", report);
        Assert.Equal("low", settings.ResolvedReasoningEffortWorker);
        Assert.Equal("xhigh", settings.ResolvedReasoningEffortFront);
        Assert.Contains("窓口: xhigh", report);

        var next = loader.Load();
        Assert.Equal(exe, next.ResolvedWorkRoot);
        Assert.Equal("次の人格", next.ResolvedFrontPersona.Text);
        Assert.Equal(Path.Combine(exe, "projects"), next.ResolvedFrameworksRoot);
        Assert.Equal(Path.Combine(exe, "new"), next.ResolvedKnowledgeRoot);
        Assert.Equal(5, next.ResolvedStagnationCycleLimit);
        Assert.Equal(4, next.ResolvedMaxFeasibilityRounds);
        Assert.Equal("medium", next.ResolvedReasoningEffortFront);
        Assert.Contains("窓口: medium", SettingsReport.Build(next, "Dummy", []));
        Assert.Equal(report, SettingsReport.Build(settings, "Dummy", []));
    }
}
