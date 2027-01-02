using Agent.App;
using Agent.Core.Knowledge;

namespace Agent.Tests;

public sealed class KnowledgeStoreTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();

    public void Dispose() => _temp.Delete(recursive: true);

    private static string Change(KnowledgeStore store, string operation) => operation switch
    {
        "append" => store.AppendKnowledge("sample", "追加", KnowledgeRole.Worker),
        "update" => store.UpdateCategoryBody("sample", "追加", KnowledgeRole.Worker),
        "create" => store.CreateCategory("sample", "例", "概要", [KnowledgeRole.Worker], "追加", KnowledgeRole.Curator),
        _ => throw new ArgumentException(operation)
    };

    private static string Reload(KnowledgeStore store)
    {
        bool refreshed = false;
        var status = KnowledgeReload.Execute(store, () =>
        {
            refreshed = store.ListCategories().Count > 0;
            return refreshed;
        });
        Assert.True(refreshed);
        return status;
    }

    [Theory]
    [InlineData("append", null)]
    [InlineData("update", null)]
    [InlineData("create", null)]
    [InlineData("append", "history.md")]
    [InlineData("update", "history.md")]
    [InlineData("create", "history.md")]
    [InlineData("append", "sample.md")]
    [InlineData("update", "sample.md")]
    [InlineData("create", "sample.md")]
    [InlineData("append", "index.md")]
    [InlineData("update", "index.md")]
    [InlineData("create", "index.md")]
    public void ChangeAndRetry(string operation, string? failure)
    {
        var root = _temp.FullName;
        var path = Path.Combine(root, "sample.md");
        var store = new KnowledgeStore(root);
        store.EnsureInitialized();
        const string original = "# 例\r\n<!-- roles: worker -->\r\n\r\n元の本文\r\n";
        if (operation != "create") File.WriteAllText(path, original);
        File.AppendAllText(store.HistoryFilePath, "\n## 以前の履歴\n");
        var history = File.ReadAllBytes(store.HistoryFilePath);
        var index = File.ReadAllBytes(store.IndexFilePath);
        store = new KnowledgeStore(root)
        {
            BeforeReplace = target =>
            {
                if (Path.GetFileName(target) == failure) throw new IOException("テスト");
            }
        };

        if (failure is "history.md" or "sample.md")
        {
            Assert.Throws<IOException>(() => Change(store, operation));
            Assert.Equal(history, File.ReadAllBytes(store.HistoryFilePath));
            Assert.Equal(index, File.ReadAllBytes(store.IndexFilePath));
            if (operation == "create") Assert.False(File.Exists(path));
            else Assert.Equal(original, File.ReadAllText(path));
            store = new KnowledgeStore(root);
        }

        var result = Change(store, operation);
        var expected = operation == "append" ? "元の本文\n\n追加" : "追加";
        Assert.Equal(expected, store.ReadCategoryBody("sample"));
        var committed = File.ReadAllText(store.HistoryFilePath);
        Assert.Contains("以前の履歴", committed);
        Assert.Single(committed.Split('\n'), line => line.StartsWith("変更ID: "));
        Assert.Contains("変更前の本文:", committed);
        if (operation != "create") Assert.Contains(original, committed);
        Assert.Contains("変更後の本文:", committed);
        Assert.Contains(File.ReadAllText(path), committed);
        if (failure == "index.md")
        {
            Assert.Contains("確定済み", result);
            Assert.Contains("再読み込み", result);
            var bodyBytes = File.ReadAllBytes(path);
            var historyBytes = File.ReadAllBytes(store.HistoryFilePath);
            Assert.Contains("目次の再生成に失敗しました: テスト", Reload(store));
            Assert.Equal(index, File.ReadAllBytes(store.IndexFilePath));
            store = new KnowledgeStore(root);
            Change(store, operation);
            Assert.Equal(expected, store.ReadCategoryBody("sample"));
            Assert.Equal(committed, File.ReadAllText(store.HistoryFilePath));
            Assert.Contains("目次を再生成しました", Reload(store));
            Assert.Equal(bodyBytes, File.ReadAllBytes(path));
            Assert.Equal(historyBytes, File.ReadAllBytes(store.HistoryFilePath));
        }
        Assert.Contains("| 例 | sample |", File.ReadAllText(store.IndexFilePath));
        Assert.DoesNotContain(_temp.GetFiles(), file => file.Extension != ".md");
    }

    [Fact]
    public void RetryingUpdateWithHiddenCommentDoesNotDuplicateHistory()
    {
        var store = new KnowledgeStore(_temp.FullName);
        const string body = "本文\n<!-- 補足 -->";
        store.UpdateCategoryBody("environment", body, KnowledgeRole.Worker);
        var history = File.ReadAllText(store.HistoryFilePath);
        Assert.Equal("本文", store.ReadCategoryBody("environment"));
        store.UpdateCategoryBody("environment", body, KnowledgeRole.Worker);
        Assert.Equal(history, File.ReadAllText(store.HistoryFilePath));
    }

    [Fact]
    public void ReadsSeeDirectEditsWithoutWritingIndexOrHistory()
    {
        var store = new KnowledgeStore(_temp.FullName);
        store.EnsureInitialized();
        var time = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(store.IndexFilePath, time);
        File.SetLastWriteTimeUtc(store.HistoryFilePath, time);
        var history = File.ReadAllBytes(store.HistoryFilePath);
        var previous = store.BuildDistribution(KnowledgeRole.Worker);
        File.WriteAllText(Path.Combine(_temp.FullName, "environment.md"),
            "# 新環境\n<!-- summary: 新要約 -->\n<!-- roles: worker -->\n\n直接編集");
        Assert.Contains(store.ListCategories(), c => c.Title == "新環境");
        Assert.Equal("直接編集", store.ReadCategoryBody("新環境"));
        Assert.Contains("新要約", store.ReadCategoryFileText("environment"));
        var current = store.BuildDistribution(KnowledgeRole.Worker);
        Assert.NotEqual(previous.ContentHash, current.ContentHash);
        Assert.Contains("直接編集", current.Section);
        Assert.DoesNotContain("直接編集", store.BuildDistribution(KnowledgeRole.Verifier).Section);
        Assert.Contains("新要約", store.BuildDistribution(KnowledgeRole.Front, indexOnly: true).Section);
        Assert.Equal(time, File.GetLastWriteTimeUtc(store.IndexFilePath));
        Assert.DoesNotContain("新要約", File.ReadAllText(store.IndexFilePath));
        var path = Path.Combine(_temp.FullName, "environment.md");
        var edited = File.ReadAllBytes(path);
        Assert.Contains("目次を再生成しました", Reload(store));
        Assert.Equal(edited, File.ReadAllBytes(path));
        Assert.Contains("新要約", File.ReadAllText(store.IndexFilePath));
        Assert.Equal(time, File.GetLastWriteTimeUtc(store.HistoryFilePath));
        Assert.Equal(history, File.ReadAllBytes(store.HistoryFilePath));
    }
}
