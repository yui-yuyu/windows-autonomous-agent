using Agent.Core.Knowledge;

namespace Agent.App;

/// <summary>共有ナレッジの「再読み込み」ボタン専用。通常の一覧表示では目次を書き換えない。</summary>
internal static class KnowledgeReload
{
    public static string Execute(KnowledgeStore store, Func<bool> refreshList)
    {
        string? indexError = null;
        try
        {
            store.RefreshIndex();
        }
        catch (Exception ex)
        {
            indexError = $"目次の再生成に失敗しました: {ex.Message}";
        }

        var loaded = refreshList();
        return indexError ?? (loaded
            ? "共有ナレッジを再読み込みし、目次を再生成しました"
            : "目次を再生成しましたが、一覧の読み込みに失敗しました");
    }
}
