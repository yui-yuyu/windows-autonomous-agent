using Agent.Core.Engine.FrontDesk;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileTransferApprovalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly ToolApprovalService _service = new();
    private readonly FileTools _files;

    public FileTransferApprovalTests()
    {
        var work = _root.CreateSubdirectory("shared").FullName;
        _files = new FileTools(work, ownFolderAbsolutePath: Path.Combine(_root.FullName, "own"),
            sharedFolders: [new(work, WorkFolderMode.ReadWrite),
                new(Path.Combine(work, "protected"), WorkFolderMode.ReadOnly)]);
    }

    private string Own(string name) => Path.Combine(_files.OwnFolder!, name);
    private string Shared(string name) => Path.Combine(_files.WorkRoot, name);

    [Fact]
    public async Task OwnFilesNeedNoApproval()
    {
        _service.Changed += () => Assert.Fail("専用領域内で承認が要求されました");
        File.WriteAllText(Own("source"), "original");
        await _files.CopyFileAsync(Own("source"), Own("copy"), _service, TestContext.Current.CancellationToken);
        await _files.MoveFileAsync(Own("copy"), Own("renamed"), _service, TestContext.Current.CancellationToken);
        Assert.Equal("original", File.ReadAllText(Own("renamed")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SharedMovesWaitForBothPathsToBeApproved(bool fromOwn, bool toOwn)
    {
        var source = fromOwn ? Own("source") : Shared("source");
        var target = toOwn ? Own("target") : Shared("target");
        File.WriteAllText(source, "original");
        var task = _files.MoveFileAsync(source, target, _service, TestContext.Current.CancellationToken);
        var request = Assert.Single(_service.Requests);
        Assert.Equal("file_move", request.ToolId);
        Assert.Contains($"移動元: {source}", request.Details);
        Assert.Contains($"移動先: {target}", request.Details);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.True(_service.Respond(request.Id, ApprovalResponse.Approve));
        Assert.Equal(target, await task);
        Assert.False(File.Exists(source));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(ApprovalResponse.Cancel)]
    [InlineData(ApprovalResponse.Reject)]
    public async Task DecliningLeavesFilesAndDirectoriesIntact(ApprovalResponse response)
    {
        File.WriteAllText(Own("source"), "original");
        File.WriteAllText(Shared("existing"), "previous");
        var move = _files.MoveFileAsync(Own("source"), "new/file", _service, TestContext.Current.CancellationToken);
        Assert.True(_service.Respond(Assert.Single(_service.Requests).Id, response));
        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        var copy = _files.CopyFileAsync(Own("source"), "existing", _service, TestContext.Current.CancellationToken);
        Assert.True(_service.Respond(Assert.Single(_service.Requests).Id, response));
        await Assert.ThrowsAsync<InvalidOperationException>(() => copy);
        Assert.False(Directory.Exists(Shared("new")));
        Assert.Equal("original", File.ReadAllText(Own("source")));
        Assert.Equal("previous", File.ReadAllText(Shared("existing")));
    }

    [Fact]
    public async Task ForbiddenMovesNeverPrompt()
    {
        _service.Changed += () => Assert.Fail("禁止操作で承認が要求されました");
        File.WriteAllText(Own("source"), "original");
        foreach (var path in new[] { Shared("protected/file"), Path.Combine(_root.FullName, "outside") })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => _files.MoveFileAsync(Own("source"), path, _service, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _files.MoveFileAsync(path, Own("target"), _service, TestContext.Current.CancellationToken));
        }
        Assert.True(File.Exists(Own("source")));
    }

    [Fact]
    public async Task CancellationAndMissingServiceCannotMoveSharedFiles()
    {
        File.WriteAllText(Shared("source"), "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _files.MoveFileAsync("source", "target", null, TestContext.Current.CancellationToken));
        using var cancel = new CancellationTokenSource();
        var move = _files.MoveFileAsync("source", "target", _service, cancel.Token);
        Assert.Single(_service.Requests);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
        Assert.Empty(_service.Requests);
        Assert.Equal("original", File.ReadAllText(Shared("source")));
        Assert.False(File.Exists(Shared("target")));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ChangedSourceInvalidatesApproval(bool move, bool replace)
    {
        var source = Shared("source");
        var target = Shared("target");
        File.WriteAllText(source, "original");
        var modified = File.GetLastWriteTimeUtc(source);
        var token = TestContext.Current.CancellationToken;
        var task = move ? _files.MoveFileAsync(source, target, _service, token)
                        : _files.CopyFileAsync(source, target, _service, token);
        var request = Assert.Single(_service.Requests);
        if (replace) File.Move(source, Shared("previous"));
        File.WriteAllText(source, replace ? "original" : "modified");
        File.SetLastWriteTimeUtc(source, modified);
        Assert.True(_service.Respond(request.Id, ApprovalResponse.Approve));
        await Assert.ThrowsAnyAsync<IOException>(() => task);
        Assert.False(File.Exists(target));
        Assert.Equal(replace ? "original" : "modified", File.ReadAllText(source));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("delete")]
    public async Task ChangedCopyDestinationInvalidatesApproval(string change)
    {
        var source = Own("source");
        var target = Shared("target");
        File.WriteAllText(source, "source");
        if (change != "create") File.WriteAllText(target, "before");
        var task = _files.CopyFileAsync(source, target, _service, TestContext.Current.CancellationToken);
        var request = Assert.Single(_service.Requests);
        if (change == "replace") File.Move(target, Shared("previous"));
        if (change == "delete") File.Delete(target);
        else File.WriteAllText(target, change == "replace" ? "before" : "edited");
        Assert.True(_service.Respond(request.Id, ApprovalResponse.Approve));
        await Assert.ThrowsAnyAsync<IOException>(() => task);
        Assert.Equal("source", File.ReadAllText(source));
        if (change == "delete") Assert.False(File.Exists(target));
        else Assert.Equal(change == "replace" ? "before" : "edited", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveRejectsNewDestinationOrTimestampChange(bool createTarget)
    {
        var source = Shared("source");
        var target = Shared("target");
        File.WriteAllText(source, "original");
        var task = _files.MoveFileAsync(source, target, _service, TestContext.Current.CancellationToken);
        var request = Assert.Single(_service.Requests);
        if (createTarget) File.WriteAllText(target, "other");
        else File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(-1));
        Assert.True(_service.Respond(request.Id, ApprovalResponse.Approve));
        await Assert.ThrowsAnyAsync<IOException>(() => task);
        Assert.Equal("original", File.ReadAllText(source));
        if (createTarget) Assert.Equal("other", File.ReadAllText(target));
        else Assert.False(File.Exists(target));
    }

    public void Dispose() => _root.Delete(true);
}
