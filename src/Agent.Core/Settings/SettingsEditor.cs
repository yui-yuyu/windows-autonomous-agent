namespace Agent.Core.Settings;

/// <summary>次回起動用の設定。開くたびに探索し、保存先は常に exe 側とする。</summary>
public sealed partial class SettingsEditor
{
    private readonly SettingsDirectories _directories;
    private readonly string _workRoot;

    public SettingsEditor(AgentSettings settings)
    {
        _directories = settings.Directories;
        _workRoot = settings.ResolvedWorkRoot;
    }

    public string FoldersPath => Path.Combine(_directories.BaseDirectory, WorkFolders.FileName);
    public string PersonaPath => Path.Combine(_directories.BaseDirectory, FrontPersona.FileName);

    public void SaveFolders(IReadOnlyList<WorkFolderEntry> entries) => WorkFolders.Save(FoldersPath, entries);
    public void SavePersona(string text) => FrontPersona.Save(PersonaPath, text);

    public (string? SourcePath, IReadOnlyList<WorkFolderEntry> Entries, bool ReadFailed) LoadFoldersForEditing()
    {
        var path = _directories.FindFolders();
        if (path is null)
        {
            return (null, [new WorkFolderEntry(_workRoot, WorkFolderMode.ReadWrite)], false);
        }
        var entries = WorkFolders.LoadRawEntries(path, out var failed);
        return (path, entries, failed);
    }

    public (string? SourcePath, string Text, bool ReadFailed) LoadPersonaForEditing()
    {
        var path = _directories.FindPersona();
        var persona = FrontPersona.LoadFrom(path, out var failed);
        return (path, persona.Text, failed);
    }
}

internal sealed record SettingsDirectories(string BaseDirectory, string AppDataDirectory)
{
    internal string? FindFolders() =>
        WorkFolders.CandidatePaths(BaseDirectory, AppDataDirectory).FirstOrDefault(File.Exists);

    internal string? FindPersona() =>
        FrontPersona.CandidatePaths(BaseDirectory, AppDataDirectory).FirstOrDefault(File.Exists);

    internal string DataPath(string name) => Path.Combine(AppDataDirectory, "WindowsAutonomousAgent", name);
}
