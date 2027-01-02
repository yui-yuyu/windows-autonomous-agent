using Agent.Core.Knowledge;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileMoveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string PathInRoot(string name) => Path.GetFullPath(name, _root.FullName);

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task WorkerMovesAndRenamesFileAndRecordsBothSteps()
    {
        var descriptor = Assert.Single(StaticToolRegistry.Files, t => t.Id == "file_move");
        Assert.True(descriptor.IsDefaultFor(KnowledgeRole.Worker));
        Assert.False(descriptor.IsDefaultFor(KnowledgeRole.Planner));
        var recorder = new StepRecorder();
        var files = new FileTools(_root.FullName, ownFolderAbsolutePath: PathInRoot("own"),
            sharedFolders: [new WorkFolder(_root.FullName, WorkFolderMode.ReadWrite)]);
        var tool = new FileMoveTool(files, recorder, TransferApproval.Approve());
        File.WriteAllBytes(PathInRoot("a.bin"), [0, 255]);

        await tool.MoveFile("a.bin", "sub/a.bin", TestContext.Current.CancellationToken);
        Assert.False(File.Exists(PathInRoot("a.bin")));
        Assert.True(File.Exists(PathInRoot("sub/a.bin")));
        var renamed = PathInRoot("sub/b.bin");
        Assert.Contains(renamed, await tool.MoveFile("sub/a.bin", renamed, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(PathInRoot("sub/a.bin")));
        Assert.Equal(new byte[] { 0, 255 }, File.ReadAllBytes(renamed));
        Assert.Equal(2, recorder.Steps.Count);
        Assert.All(recorder.Steps, step =>
        {
            Assert.Equal("file_move", step.ToolName);
            Assert.True(step.Succeeded);
        });
    }

    [Fact]
    public async Task MovesToAnAncestorOfTheSourceDirectory()
    {
        var files = new FileTools(_root.FullName);
        Directory.CreateDirectory(PathInRoot("sub"));
        var source = PathInRoot("sub/input");
        File.WriteAllText(source, "original");

        await files.MoveFileAsync("sub/input", "output", TransferApproval.Approve(), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(source));
        Assert.Equal("original", File.ReadAllText(PathInRoot("output")));
    }

    [Fact]
    public async Task RejectsOutsidePathsAtEitherEnd()
    {
        var files = new FileTools(PathInRoot("work"));
        File.WriteAllText(PathInRoot("outside"), "outside");
        File.WriteAllText(PathInRoot("work/input"), "input");

        await Assert.ThrowsAsync<InvalidOperationException>(() => files.MoveFileAsync("../outside", "output", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.MoveFileAsync("input", PathInRoot("output"), TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.True(File.Exists(PathInRoot("outside")));
        Assert.True(File.Exists(PathInRoot("work/input")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadOnlyRootIsNeverRedirected(bool explicitFolders)
    {
        var work = PathInRoot("work");
        var own = PathInRoot("own");
        var files = new FileTools(work, ownFolderAbsolutePath: own,
            sharedFolders: explicitFolders ? [new WorkFolder(work, WorkFolderMode.ReadOnly)] : null);
        File.WriteAllText(PathInRoot("work/input"), "shared");
        var input = PathInRoot("own/input");
        File.WriteAllText(input, "own");

        foreach (var root in new[] { "", work })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                files.MoveFileAsync(Path.Combine(root, "input"), PathInRoot("own/output"), TransferApproval.Approve(), TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                files.MoveFileAsync(input, Path.Combine(root, "output"), TransferApproval.Approve(), TestContext.Current.CancellationToken));
        }
        Assert.Equal("shared", File.ReadAllText(PathInRoot("work/input")));
        Assert.Equal("own", File.ReadAllText(input));
    }

    [Fact]
    public async Task ExistingDestinationPreservesBothFilesAndRecordsFailure()
    {
        var recorder = new StepRecorder();
        var tool = new FileMoveTool(new FileTools(_root.FullName), recorder);
        File.WriteAllText(PathInRoot("a"), "first");
        File.WriteAllText(PathInRoot("b"), "second");

        await Assert.ThrowsAnyAsync<IOException>(() => tool.MoveFile("a", "b", TestContext.Current.CancellationToken));
        Assert.Equal("first", File.ReadAllText(PathInRoot("a")));
        Assert.Equal("second", File.ReadAllText(PathInRoot("b")));
        Assert.False(Assert.Single(recorder.Steps).Succeeded);
    }

    [Fact]
    public async Task RejectsDirectoryWithoutCreatingDestination()
    {
        var files = new FileTools(_root.FullName);
        Directory.CreateDirectory(PathInRoot("source"));
        await Assert.ThrowsAnyAsync<IOException>(() => files.MoveFileAsync("source", "new/target", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.True(Directory.Exists(PathInRoot("source")));
        Assert.False(Directory.Exists(PathInRoot("new")));
    }
}
