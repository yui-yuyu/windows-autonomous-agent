using System.Diagnostics;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class FileAccessBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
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

    private void LinkDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, _input);
            return;
        }
        // ジャンクションは開発者モード不要。
        using var process = Process.Start(new ProcessStartInfo("cmd.exe",
            $"/d /c mklink /J \"{path}\" \"{_input}\"") { UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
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
        LinkDirectory(Path.Combine(_output, "linked"));
        var file = Path.Combine("linked", "data.txt");
        var source = Path.Combine(_input, "data.txt");
        Assert.Empty(_files.ListDirectory().Entries);
        Assert.Throws<InvalidOperationException>(() => _files.ListDirectory("linked"));
        Assert.Throws<ArgumentException>(() => _files.ListFiles(".", "linked/*"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.ReadTextAsync(file, cancellationToken: token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.WriteTextAsync(file, "new", token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.ReplaceRegexAsync(file, ".", "x", token));
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(file, "copy.txt"));
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(source, "linked/sub/copy.txt"));
        Assert.False(Directory.Exists(Path.Combine(_input, "sub")));
        Assert.Equal("original", File.ReadAllText(source));
    }

    [Fact]
    public void ChecksRedirectedDestinationAfterSuccessfulCopy()
    {
        var files = new FileTools(_input, ownFolderAbsolutePath: _output,
            sharedFolders: [new(_input, WorkFolderMode.ReadOnly)]);
        var saved = files.CopyFile("data.txt", "sub/copy.txt");
        Assert.Equal("original", File.ReadAllText(saved));
        Directory.Move(Path.Combine(_output, "sub"), Path.Combine(_output, "previous"));
        LinkDirectory(Path.Combine(_output, "sub"));
        Assert.Throws<InvalidOperationException>(() => files.CopyFile("data.txt", "sub/copy.txt"));
        Assert.False(File.Exists(Path.Combine(_input, "copy.txt")));
    }

    [Fact]
    public async Task RejectsFileLinksIncludingDanglingTargetsOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.Current.CancellationToken;
        var source = Path.Combine(_input, "data.txt");
        var missing = Path.Combine(_input, "missing");
        File.CreateSymbolicLink(Path.Combine(_output, "link"), source);
        File.CreateSymbolicLink(Path.Combine(_output, "dangling"), missing);
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile("link", "copy"));
        Assert.Throws<InvalidOperationException>(() => _files.CopyFile(source, "dangling"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _files.WriteTextAsync("link", "new", token));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.False(File.Exists(missing));
    }

    public void Dispose() => _root.Delete(true);
}
