using Agent.Core.State;

namespace Agent.Tests;

public sealed class AgentStateStoreTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private string StatePath => Path.Combine(_temp.FullName, "state.json");

    public void Dispose() => _temp.Delete(recursive: true);

    [Theory]
    [InlineData("{", StateLoadStatus.Invalid)]
    [InlineData("{\"totalTokens\":42}", StateLoadStatus.Invalid)]
    [InlineData("{\"frameworks\":null}", StateLoadStatus.Invalid)]
    [InlineData(" \r\n\t", StateLoadStatus.Blank)]
    public async Task UnusableFileIsPreservedAcrossSaves(string content, StateLoadStatus expected)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(StatePath, content, token);
        var store = new AgentStateStore(StatePath);
        var result = await store.LoadAsync(token);

        Assert.Equal(expected, result.Status);
        Assert.NotNull(result.BackupPath);
        Assert.Equal(content, await File.ReadAllTextAsync(result.BackupPath, token));
        Assert.Equal(0, result.State.TotalTokens);
        result.State.TotalTokens = 17;
        await store.SaveAsync(result.State, token);
        var restored = await new AgentStateStore(StatePath).LoadAsync(token);
        Assert.Equal(StateLoadStatus.Restored, restored.Status);
        Assert.Equal(17, restored.State.TotalTokens);
        Assert.Equal(content, await File.ReadAllTextAsync(result.BackupPath, token));
    }

    [Fact]
    public async Task ReadFailureBlocksSavesEvenAfterPathBecomesWritable()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(StatePath);
        var store = new AgentStateStore(StatePath);
        var result = await store.LoadAsync(token);
        Assert.Equal(StateLoadStatus.ReadFailed, result.Status);

        await store.SaveAsync(result.State, token);
        Assert.True(Directory.Exists(StatePath));
        Directory.Delete(StatePath);
        await File.WriteAllTextAsync(StatePath, "original", token);
        await store.SaveAsync(result.State, token);
        Assert.Equal("original", await File.ReadAllTextAsync(StatePath, token));
    }

    [Fact]
    public async Task FailedBackupKeepsOriginalInPlace()
    {
        // 原本と .tmp は作成可能だが、バックアップ名だけが 255 文字を超える。
        var path = Path.Combine(_temp.FullName, new string('a', 210));
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "{", token);
        var store = new AgentStateStore(path);
        var result = await store.LoadAsync(token);
        Assert.Equal(StateLoadStatus.Invalid, result.Status);
        Assert.Null(result.BackupPath);
        Assert.NotNull(result.Error);
        await store.SaveAsync(result.State, token);
        Assert.Equal("{", await File.ReadAllTextAsync(path, token));
    }
}
