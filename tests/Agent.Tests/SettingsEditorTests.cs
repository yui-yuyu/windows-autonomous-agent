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
}
