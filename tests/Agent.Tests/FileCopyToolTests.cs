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
    public async Task CopiesBinaryFromReadOnlyFolderAndRecordsDestination()
    {
        var recorder = new StepRecorder();
        var tool = new FileCopyTool(_files, recorder, TransferApproval.Approve());
        var target = Path.Combine(_files.WorkRoot, "sub", "copy.bin");
        Assert.Contains(target, await tool.CopyFile(_source, Path.Combine("sub", "copy.bin"), TestContext.Current.CancellationToken));
        Assert.Equal(File.ReadAllBytes(_source), File.ReadAllBytes(target));
        var step = Assert.Single(recorder.Steps);
        Assert.Equal("file_copy", step.ToolName);
        Assert.True(step.Succeeded);
    }

    [Fact]
    public async Task OverwritesExistingFile()
    {
        var target = Path.Combine(_files.WorkRoot, "copy.bin");
        File.WriteAllText(target, "previous");
        await _files.CopyFileAsync(_source, target, TransferApproval.Approve(), TestContext.Current.CancellationToken);
        Assert.Equal(File.ReadAllBytes(_source), File.ReadAllBytes(target));
    }

    [Fact]
    public async Task RejectsOutsideSourceAndDestination()
    {
        var outside = Path.Combine(_root.FullName, "outside");
        File.WriteAllText(outside, "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(outside, "copy.bin", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(_source, "../outside", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.Equal("original", File.ReadAllText(outside));
    }

    [Fact]
    public async Task RejectsReadOnlyDestinationAndEscapingRedirect()
    {
        var target = Path.Combine(_root.FullName, "input", "copy.bin");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(_source, target, TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(_source, "../input/copy.bin", TransferApproval.Approve(), TestContext.Current.CancellationToken));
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
    public async Task RedirectsRelativeDestinationFromReadOnlyRoot()
    {
        var input = Path.GetDirectoryName(_source)!;
        var files = new FileTools(input, ownFolderAbsolutePath: _own,
            sharedFolders: [new(input, WorkFolderMode.ReadOnly)]);
        Assert.Equal(Path.Combine(_own, "copy.bin"), await files.CopyFileAsync("data.bin", "copy.bin", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(input, "copy.bin")));
    }

    [Fact]
    public async Task RejectsDirectorySource()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(".", "copy", TransferApproval.Approve(), TestContext.Current.CancellationToken));
    }

    public void Dispose() => _root.Delete(true);
}
