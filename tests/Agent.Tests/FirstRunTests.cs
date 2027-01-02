using Agent.Core.Settings;
using Agent.Core.State;

namespace Agent.Tests;

public class FirstRunTests
{
    [Fact]
    public void MissingFoldersJsonUsesNonexistentWorkRootAsPrimary()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var folders = WorkFolders.LoadFrom(null, root);

        Assert.Equal(Path.GetFullPath(root), folders.Primary.Path);
        Assert.Equal(WorkFolderMode.ReadWrite, folders.Primary.Mode);
    }

    [Fact]
    public void MissingPersonaFileReturnsDefaultPersonaWithoutSourcePath()
    {
        var persona = FrontPersona.LoadFrom(null);

        Assert.Equal(FrontPersona.DefaultPersona, persona.Text);
        Assert.Null(persona.SourcePath);
    }

    [Fact]
    public async Task MissingStateDirectoryAllowsFreshLoadAndFirstSave()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "WindowsAutonomousAgent", "state.json");
            var store = new AgentStateStore(path);
            var cancellationToken = TestContext.Current.CancellationToken;
            var result = await store.LoadAsync(cancellationToken);
            Assert.Equal(StateLoadStatus.Missing, result.Status);
            var state = result.State;
            Assert.Empty(state.Frameworks);

            state.TotalTokens = 42;
            await store.SaveAsync(state, cancellationToken);

            var restored = await new AgentStateStore(path).LoadAsync(cancellationToken);
            Assert.Equal(StateLoadStatus.Restored, restored.Status);
            Assert.Equal(42, restored.State.TotalTokens);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
