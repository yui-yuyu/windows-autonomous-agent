using Agent.Core.Knowledge;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileMoveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string PathInRoot(string name) => Path.Combine(_root.FullName, name);

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void WorkerMovesAndRenamesFileAndRecordsBothSteps()
    {
        var descriptor = Assert.Single(StaticToolRegistry.Files, t => t.Id == "file_move");
        Assert.True(descriptor.IsDefaultFor(KnowledgeRole.Worker));
        Assert.False(descriptor.IsDefaultFor(KnowledgeRole.Planner));
        var recorder = new StepRecorder();
        var files = new FileTools(_root.FullName, ownFolderAbsolutePath: PathInRoot("own"),
            sharedFolders: [new WorkFolder(_root.FullName, WorkFolderMode.ReadWrite)]);
        var tool = new FileMoveTool(files, recorder);
        File.WriteAllBytes(PathInRoot("a.bin"), [0, 255]);

        tool.MoveFile("a.bin", "sub/a.bin");
        Assert.False(File.Exists(PathInRoot("a.bin")));
        Assert.True(File.Exists(PathInRoot("sub/a.bin")));
        var renamed = PathInRoot("sub/b.bin");
        Assert.Contains(renamed, tool.MoveFile("sub/a.bin", renamed));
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
    public void RejectsOutsidePathsAtEitherEnd()
    {
        var files = new FileTools(PathInRoot("work"));
        File.WriteAllText(PathInRoot("outside"), "outside");
        File.WriteAllText(PathInRoot("work/input"), "input");

        Assert.Throws<InvalidOperationException>(() => files.MoveFile("../outside", "output"));
        Assert.Throws<InvalidOperationException>(() => files.MoveFile("input", PathInRoot("output")));
        Assert.True(File.Exists(PathInRoot("outside")));
        Assert.True(File.Exists(PathInRoot("work/input")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOnlyRootIsNeverRedirected(bool explicitFolders)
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
            Assert.Throws<InvalidOperationException>(() =>
                files.MoveFile(Path.Combine(root, "input"), PathInRoot("own/output")));
            Assert.Throws<InvalidOperationException>(() =>
                files.MoveFile(input, Path.Combine(root, "output")));
        }
        Assert.Equal("shared", File.ReadAllText(PathInRoot("work/input")));
        Assert.Equal("own", File.ReadAllText(input));
    }

    [Fact]
    public void ExistingDestinationPreservesBothFilesAndRecordsFailure()
    {
        var recorder = new StepRecorder();
        var tool = new FileMoveTool(new FileTools(_root.FullName), recorder);
        File.WriteAllText(PathInRoot("a"), "first");
        File.WriteAllText(PathInRoot("b"), "second");

        Assert.ThrowsAny<IOException>(() => tool.MoveFile("a", "b"));
        Assert.Equal("first", File.ReadAllText(PathInRoot("a")));
        Assert.Equal("second", File.ReadAllText(PathInRoot("b")));
        Assert.False(Assert.Single(recorder.Steps).Succeeded);
    }

    [Fact]
    public void RejectsDirectoryWithoutCreatingDestination()
    {
        var files = new FileTools(_root.FullName);
        Directory.CreateDirectory(PathInRoot("source"));
        Assert.ThrowsAny<IOException>(() => files.MoveFile("source", "new/target"));
        Assert.True(Directory.Exists(PathInRoot("source")));
        Assert.False(Directory.Exists(PathInRoot("new")));
    }
}
