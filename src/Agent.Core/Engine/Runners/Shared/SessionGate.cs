namespace Agent.Core.Engine.Runners.Shared;

/// <summary>履歴の復元から保存までを直列化し、失敗したターンの配布状態を破棄する。</summary>
internal sealed class SessionGate
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    internal KnowledgeDistributionState Distribution { get; } = new();

    internal Task RunAsync(Func<Task> action, CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            await action();
            return true;
        }, cancellationToken);

    internal async Task<T> RunAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken, bool ephemeral = false)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var result = await action();
            if (!ephemeral)
            {
                // 履歴の保存完了がターンの確定境界。中止の確認は処理側で保存前に済ませ、
                // 保存後に届いた中止で結果や配布状態を取り消さない。
                // 保存失敗を診断だけで処理するセッションは、保存側で候補を破棄済み。
                Distribution.Commit();
            }
            return result;
        }
        catch
        {
            if (!ephemeral)
            {
                Distribution.Forget();
            }
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }
}
