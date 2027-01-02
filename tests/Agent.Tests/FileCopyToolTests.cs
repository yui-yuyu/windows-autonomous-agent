using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileCopyToolTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly FileTools _files;
    private readonly string _source;
    private readonly string _own;

    public FileCopyToolTests()
    {
        var input = _root.CreateSubdirectory("input").FullName;
        var output = Path.Combine(_root.FullName, "output");
        _own = Path.Combine(_root.FullName, "own");
        _source = Path.Combine(input, "data.bin");
        File.WriteAllBytes(_source, [0, 255, 128]);
        _files = new FileTools(output, ownFolderAbsolutePath: _own, sharedFolders:
            [new(output, WorkFolderMode.ReadWrite), new(input, WorkFolderMode.ReadOnly)]);
    }

    [Fact]
    public void CopiesBinaryFromReadOnlyFolderAndRecordsDestination()
    {
        var recorder = new StepRecorder();
        var tool = new FileCopyTool(_files, recorder);
        var target = Path.Combine(_files.WorkRoot, "sub", "copy.bin");
        Assert.Contains(target, tool.CopyFile(_source, Path.Combine("sub", "copy.bin")));
        Assert.Equal(File.ReadAllBytes(_source), File.ReadAllBytes(target));
        var step = Assert.Single(recorder.Steps);
        Assert.Equal("file_copy", step.ToolName);
        Assert.True(step.Succeeded);
    }

    [Fact]
    public void OverwritesExistingFile()
    {
        var target = Path.Combine(_files.WorkRoot, "copy.bin");
        File.WriteAllText(target, "previous");
        _files.CopyFile(_source, target);
        Assert.Equal(File.ReadAllBytes(_source), File.ReadAllBytes(target));
    }

    [Fact]
    public void RejectsOutsideSourceAndDestination()
    {
        var outside = Path.Combine(_root.FullName, "outside");
        File.WriteAllText(outside, "original");
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(outside, "copy.bin"));
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(_source, "../outside"));
        Assert.Equal("original", File.ReadAllText(outside));
    }

    [Fact]
    public void RejectsReadOnlyDestinationAndEscapingRedirect()
    {
        var target = Path.Combine(_root.FullName, "input", "copy.bin");
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(_source, target));
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(_source, "../input/copy.bin"));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task WriteTextRejectsEscapingRedirect()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _files.WriteTextAsync("../input/new.txt", "new", TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "input", "new.txt")));
    }

    [Fact]
    public async Task ReplaceRegexRejectsEscapingRedirect()
    {
        var target = Path.Combine(_root.FullName, "input", "existing.txt");
        File.WriteAllText(target, "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _files.ReplaceRegexAsync("../input/existing.txt", "original", "changed",
                TestContext.Current.CancellationToken));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Fact]
    public void RedirectsRelativeDestinationFromReadOnlyRoot()
    {
        var input = Path.GetDirectoryName(_source)!;
        var files = new FileTools(input, ownFolderAbsolutePath: _own,
            sharedFolders: [new(input, WorkFolderMode.ReadOnly)]);
        Assert.Equal(Path.Combine(_own, "copy.bin"), files.CopyFile("data.bin", "copy.bin"));
        Assert.False(File.Exists(Path.Combine(input, "copy.bin")));
    }

    [Fact]
    public void RejectsDirectorySource()
    {
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(".", "copy"));
    }

    public void Dispose() => _root.Delete(true);
}
