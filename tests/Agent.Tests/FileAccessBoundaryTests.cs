using Agent.Core.Engine.FrontDesk;
using System.Diagnostics;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileAccessBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly List<FileSystemInfo> _links = [];
    private readonly string _input;
    private readonly string _output;
    private readonly FileTools _files;

    public FileAccessBoundaryTests()
    {
        _input = _root.CreateSubdirectory("input").FullName;
        _output = _root.CreateSubdirectory("output").FullName;
        File.WriteAllText(Path.Combine(_input, "data.txt"), "original");
        _files = new FileTools(_output, ownFolderAbsolutePath: Path.Combine(_root.FullName, "own"),
            sharedFolders: [new(_input, WorkFolderMode.ReadOnly), new(_output, WorkFolderMode.ReadWrite)]);
    }

    private void LinkDirectory(string name)
    {
        var path = Path.Combine(_output, name);
        if (!OperatingSystem.IsWindows())
        {
            _links.Add(Directory.CreateSymbolicLink(path, _input));
            return;
        }
        // 一時フォルダのパスを cmd のコマンド文字列に展開しない。
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c mklink /J output\\{name} input")
        {
            WorkingDirectory = _root.FullName,
            UseShellExecute = false,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"mklink /J failed ({process.ExitCode}): {error}");
        _links.Add(new DirectoryInfo(path));
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal("original", File.ReadAllText(Path.Combine(path, "data.txt")));
    }

    [Fact]
    public void WindowsHoldsParentUntilScopeIsDisposed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var moved = Path.Combine(_root.FullName, "moved");
        using (var scope = new FileAccessScope())
        {
            scope.DirectoryPath(_output);
            Assert.Throws<IOException>(() => Directory.Move(_output, moved));
        }
        Directory.Move(_output, moved);
    }

    [Fact]
    public async Task NormalTextOperationsPreservePathsAndEncoding()
    {
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine("sub", "data.txt");
        var saved = await _files.WriteTextAsync(file, "先頭\n後半", token);
        Assert.Equal(Path.Combine(_output, file), saved);
        Assert.Equal(file, Assert.Single(_files.ListFiles("sub", "*.txt")));
        Assert.Equal("後半", await _files.ReadTextAsync(file, 2, 1, token));
        Assert.Equal(1, await _files.ReplaceRegexAsync(file, "後半", "末", token));
        Assert.Equal("先頭\n末"u8.ToArray(), File.ReadAllBytes(saved));
    }

    [Fact]
    public async Task RejectsLinkedDirectoryAcrossOperations()
    {
        var token = TestContext.Current.CancellationToken;
        LinkDirectory("linked");
        var file = Path.Combine("linked", "data.txt");
        var source = Path.Combine(_input, "data.txt");
        Assert.Empty(_files.ListDirectory().Entries);
        Assert.Throws<InvalidOperationException>(() => _files.ListDirectory("linked"));
        Assert.Throws<ArgumentException>(() => _files.ListFiles(".", "linked/*"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.ReadTextAsync(file, cancellationToken: token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.WriteTextAsync(file, "new", token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.ReplaceRegexAsync(file, ".", "x", token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(file, "copy.txt", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(source, "linked/sub/copy.txt", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_input, "sub")));
        Assert.Equal("original", File.ReadAllText(source));
    }

    [Fact]
    public async Task ChecksRedirectedDestinationAfterSuccessfulCopy()
    {
        var files = new FileTools(_input, ownFolderAbsolutePath: _output,
            sharedFolders: [new(_input, WorkFolderMode.ReadOnly)]);
        var saved = await files.CopyFileAsync("data.txt", "sub/copy.txt", TransferApproval.Approve(), TestContext.Current.CancellationToken);
        Assert.Equal("original", File.ReadAllText(saved));
        Directory.Move(Path.Combine(_output, "sub"), Path.Combine(_output, "previous"));
        LinkDirectory("sub");
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.CopyFileAsync("data.txt", "sub/copy.txt", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_input, "copy.txt")));
    }

    [Fact]
    public async Task RejectsFileLinksIncludingDanglingTargetsOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.Current.CancellationToken;
        var source = Path.Combine(_input, "data.txt");
        var missing = Path.Combine(_input, "missing");
        _links.Add(File.CreateSymbolicLink(Path.Combine(_output, "link"), source));
        _links.Add(File.CreateSymbolicLink(Path.Combine(_output, "dangling"), missing));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync("link", "copy", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.CopyFileAsync(source, "dangling", TransferApproval.Approve(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.WriteTextAsync("link", "new", token));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task MoveRechecksDestinationAfterApproval()
    {
        var service = new ToolApprovalService();
        var source = Path.Combine(_output, "source");
        File.WriteAllText(source, "original");
        var move = _files.MoveFileAsync(source, "linked/target", service, TestContext.Current.CancellationToken);
        var request = Assert.Single(service.Requests);
        LinkDirectory("linked");
        Assert.True(service.Respond(request.Id, ApprovalResponse.Approve));
        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        Assert.Equal("original", File.ReadAllText(source));
        Assert.False(File.Exists(Path.Combine(_input, "target")));
    }

    public void Dispose()
    {
        // Windows のジャンクションを再帰削除に含めず、先にリンク自体だけを削除する。
        foreach (var link in _links)
        {
            link.Delete();
        }
        _root.Delete(recursive: true);
    }
}
