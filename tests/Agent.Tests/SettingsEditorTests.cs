using Agent.Core.Tools;
using System.Text.Json.Nodes;
using Agent.Core.Settings;

namespace Agent.Tests;

public sealed class SettingsEditorTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string Exe => Path.Combine(_temp.FullName, "exe");
    private string AppData => Path.Combine(_temp.FullName, "AppData");

    private AgentSettings Load() => new AgentSettingsLoader(
        new Dictionary<string, string> { ["AGENT_WORK_ROOT"] = _temp.FullName },
        [], new SettingsDirectories(Exe, AppData)).Load();

    public void Dispose() => _temp.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopeningEditorsReadsSavedFilesWithoutChangingRunningSettings(bool hasLegacyFiles)
    {
        var personaPaths = FrontPersona.CandidatePaths(Exe, AppData).ToArray();
        var folderPaths = WorkFolders.CandidatePaths(Exe, AppData).ToArray();
        if (hasLegacyFiles)
        {
            FrontPersona.Save(personaPaths[1], "旧人格");
            WorkFolders.Save(folderPaths[1], [new(_temp.FullName, WorkFolderMode.ReadOnly)]);
        }

        var settings = Load();
        var editor = new SettingsEditor(settings);
        var persona = settings.ResolvedFrontPersona;
        var folders = settings.ResolvedWorkFolders;
        Assert.Equal(hasLegacyFiles ? personaPaths[1] : null, persona.SourcePath);
        Assert.Equal(hasLegacyFiles ? folderPaths[1] : null, folders.SourcePath);
        Assert.Equal(hasLegacyFiles ? "旧人格" : FrontPersona.DefaultPersona, persona.Text);
        Assert.Equal((persona.SourcePath, persona.Text, false), editor.LoadPersonaForEditing());
        var initial = editor.LoadFoldersForEditing();
        Assert.False(initial.ReadFailed);
        Assert.Equal(folders.SourcePath, initial.SourcePath);
        Assert.Equal(new WorkFolderEntry(folders.Primary.Path, folders.Primary.Mode), Assert.Single(initial.Entries));

        var saved = new WorkFolderEntry("%USERPROFILE%/new", WorkFolderMode.ReadOnly);
        editor.SavePersona("新人格");
        editor.SaveFolders([saved]);

        Assert.Equal((personaPaths[0], "新人格", false), editor.LoadPersonaForEditing());
        var reopened = editor.LoadFoldersForEditing();
        Assert.False(reopened.ReadFailed);
        Assert.Equal(folderPaths[0], reopened.SourcePath);
        Assert.Equal(saved, Assert.Single(reopened.Entries));
        Assert.Same(persona, settings.ResolvedFrontPersona);
        Assert.Same(folders, settings.ResolvedWorkFolders);
    }

    [Fact]
    public void LockedPersonaIsDistinctFromEmptyPersona()
    {
        var settings = Load();
        var editor = new SettingsEditor(settings);
        var path = Path.Combine(Exe, FrontPersona.FileName);
        FrontPersona.Save(path, "");
        Assert.Equal((path, FrontPersona.DefaultPersona, false), editor.LoadPersonaForEditing());

        using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal((path, FrontPersona.DefaultPersona, true), editor.LoadPersonaForEditing());
    }

    [Fact]
    public void InvalidFoldersJsonIsDistinctFromMissingOrEmptyList()
    {
        var settings = Load();
        var editor = new SettingsEditor(settings);
        var path = Path.Combine(Exe, WorkFolders.FileName);
        Assert.Null(editor.LoadFoldersForEditing().SourcePath);
        WorkFolders.Save(path, []);
        Assert.False(editor.LoadFoldersForEditing().ReadFailed);

        File.WriteAllText(path, "[");
        var result = editor.LoadFoldersForEditing();
        Assert.Equal(path, result.SourcePath);
        Assert.True(result.ReadFailed);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public void ToolsRoundTripBundledDefinitionsAndPreferSavedCopy()
    {
        var editor = new SettingsEditor(Load());
        var missing = editor.LoadToolsForEditing();
        Assert.Null(missing.SourcePath);
        Assert.False(missing.ReadFailed);
        Assert.Empty(missing.Entries);

        var legacy = Path.Combine(AppData, "WindowsAutonomousAgent", "tools.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tools.json"), legacy);
        var original = File.ReadAllText(legacy);
        var loaded = editor.LoadToolsForEditing();
        Assert.False(loaded.ReadFailed);
        Assert.Equal(legacy, loaded.SourcePath);
        Assert.Equal(["xleak", "pdftotext", "pandoc"], loaded.Entries.Select(t => t.Id));

        editor.SaveTools(loaded.Entries);
        var path = Path.Combine(Exe, "config", "tools.json");
        var saved = File.ReadAllText(path);
        Assert.Contains("読み取り", saved);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(saved)));

        var item = loaded.Entries[0];
        item.AllowedArguments = "read\r\nwrite";
        item.VersionArgs = "--check\nfile name";
        item.RequiresApproval = true;
        editor.SaveTools([item]);
        var reopened = editor.LoadToolsForEditing();
        Assert.Equal(path, reopened.SourcePath);
        Assert.True(Assert.Single(reopened.Entries).RequiresApproval);
        var tool = ToolRegistry.LoadFromFile(path).GetRequired("xleak");
        Assert.Equal(["read", "write"], tool.AllowedArguments);
        Assert.Equal(["--check", "file name"], tool.VersionArgs);
        Assert.Equal(original, File.ReadAllText(legacy));

        editor.SaveTools([]);
        Assert.Empty(editor.LoadToolsForEditing().Entries);
        Assert.False(editor.LoadToolsForEditing().ReadFailed);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"tools\":null}")]
    [InlineData("{\"tools\":[null]}")]
    public void BrokenToolsConfigDoesNotFallBack(string json)
    {
        var editor = new SettingsEditor(Load());
        var legacy = Path.Combine(AppData, "WindowsAutonomousAgent", "tools.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "{\"tools\":[]}");
        Directory.CreateDirectory(Path.GetDirectoryName(editor.ToolsPath)!);
        File.WriteAllText(editor.ToolsPath, json);
        var result = editor.LoadToolsForEditing();
        Assert.Equal(editor.ToolsPath, result.SourcePath);
        Assert.True(result.ReadFailed);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public void UneditedArgumentListsPreserveEmptyStringsAndEmbeddedNewlines()
    {
        var editor = new SettingsEditor(Load());
        Directory.CreateDirectory(Path.GetDirectoryName(editor.ToolsPath)!);
        File.WriteAllText(editor.ToolsPath, """
            {"tools":[{"id":"abc","path":"a.exe","allowedArguments":[""],
                       "versionArgs":["a\nb",""]}]}
            """);
        var item = Assert.Single(editor.LoadToolsForEditing().Entries);
        editor.SaveTools([item]);
        var tool = ToolRegistry.LoadFromFile(editor.ToolsPath).GetRequired("abc");
        Assert.Equal([""], tool.AllowedArguments);
        Assert.Equal(["a\nb", ""], tool.VersionArgs);

        item.AllowedArguments = "read";
        editor.SaveTools([item]);
        tool = ToolRegistry.LoadFromFile(editor.ToolsPath).GetRequired("abc");
        Assert.Equal(["read"], tool.AllowedArguments);
        Assert.Equal(["a\nb", ""], tool.VersionArgs);
    }

    [Fact]
    public void MaximumWholeSecondTimeoutCanBeSavedAndScheduled()
    {
        var editor = new SettingsEditor(Load());
        editor.SaveTools([new ToolEditItem { Id = "abc", Path = "a.exe", TimeoutSeconds = "4294967" }]);
        var tool = ToolRegistry.LoadFromFile(editor.ToolsPath).GetRequired("abc");
        Assert.Equal(4_294_967, tool.TimeoutSeconds);
        using var deadline = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromSeconds(tool.TimeoutSeconds));
    }

    [Theory]
    [InlineData("b", "b.exe", "4294968")]
    [InlineData("b", "b.exe", "5000000")]
    [InlineData("ABC", "b.exe", "60")]
    [InlineData(" ", "b.exe", "60")]
    [InlineData("b", " ", "60")]
    [InlineData("b", "b.exe", "0")]
    [InlineData("b", "b.exe", "-1")]
    [InlineData("b", "b.exe", "abc")]
    public void InvalidToolLeavesExistingFileUntouched(string id, string path, string timeout)
    {
        var editor = new SettingsEditor(Load());
        var first = new ToolEditItem { Id = "abc", Path = "a.exe" };
        editor.SaveTools([first]);
        var before = File.ReadAllText(editor.ToolsPath);
        var invalid = new ToolEditItem { Id = id, Path = path, TimeoutSeconds = timeout };
        Assert.Throws<ArgumentException>(() => editor.SaveTools([first, invalid]));
        Assert.Equal(before, File.ReadAllText(editor.ToolsPath));
    }
}
