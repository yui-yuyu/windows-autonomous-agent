using Agent.Core.Settings;

namespace Agent.Tests;

public sealed class SettingsEditorTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string Exe => Path.Combine(_temp.FullName, "exe");
    private string AppData => Path.Combine(_temp.FullName, "AppData");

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

        var settings = new AgentSettings(Exe, AppData) { WorkRoot = _temp.FullName };
        var persona = settings.ResolvedFrontPersona;
        var folders = settings.ResolvedWorkFolders;
        Assert.Equal(hasLegacyFiles ? personaPaths[1] : null, persona.SourcePath);
        Assert.Equal(hasLegacyFiles ? folderPaths[1] : null, folders.SourcePath);
        Assert.Equal(hasLegacyFiles ? "旧人格" : FrontPersona.DefaultPersona, persona.Text);
        Assert.Equal((persona.SourcePath, persona.Text, false), settings.LoadPersonaForEditing());
        var initial = settings.LoadFoldersForEditing();
        Assert.False(initial.ReadFailed);
        Assert.Equal(folders.SourcePath, initial.SourcePath);
        Assert.Equal(new WorkFolderEntry(folders.Primary.Path, folders.Primary.Mode), Assert.Single(initial.Entries));

        var saved = new WorkFolderEntry("%USERPROFILE%/new", WorkFolderMode.ReadOnly);
        FrontPersona.Save(personaPaths[0], "新人格");
        WorkFolders.Save(folderPaths[0], [saved]);

        Assert.Equal((personaPaths[0], "新人格", false), settings.LoadPersonaForEditing());
        var reopened = settings.LoadFoldersForEditing();
        Assert.False(reopened.ReadFailed);
        Assert.Equal(folderPaths[0], reopened.SourcePath);
        Assert.Equal(saved, Assert.Single(reopened.Entries));
        Assert.Same(persona, settings.ResolvedFrontPersona);
        Assert.Same(folders, settings.ResolvedWorkFolders);
    }

    [Fact]
    public void LockedPersonaIsDistinctFromEmptyPersona()
    {
        var settings = new AgentSettings(Exe, AppData);
        var path = Path.Combine(Exe, FrontPersona.FileName);
        FrontPersona.Save(path, "");
        Assert.Equal((path, FrontPersona.DefaultPersona, false), settings.LoadPersonaForEditing());

        using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal((path, FrontPersona.DefaultPersona, true), settings.LoadPersonaForEditing());
    }

    [Fact]
    public void InvalidFoldersJsonIsDistinctFromMissingOrEmptyList()
    {
        var settings = new AgentSettings(Exe, AppData) { WorkRoot = _temp.FullName };
        var path = Path.Combine(Exe, WorkFolders.FileName);
        Assert.Null(settings.LoadFoldersForEditing().SourcePath);
        WorkFolders.Save(path, []);
        Assert.False(settings.LoadFoldersForEditing().ReadFailed);

        File.WriteAllText(path, "[");
        var result = settings.LoadFoldersForEditing();
        Assert.Equal(path, result.SourcePath);
        Assert.True(result.ReadFailed);
        Assert.Empty(result.Entries);
    }
}
