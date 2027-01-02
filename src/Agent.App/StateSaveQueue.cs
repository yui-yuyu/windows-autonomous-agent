using Agent.Core.State;

namespace Agent.App;

/// <summary>画面への投稿待ちも含めて保存を追跡する。ファイル排他は AgentStateStore が担う。</summary>
internal sealed class StateSaveQueue(Func<Task<StateSaveResult>> save)
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pending;
    private bool _closed;

    public async Task<StateSaveResult> SaveAsync(TaskScheduler? scheduler = null)
    {
        lock (_gate)
        {
            if (_closed) return StateSaveResult.Blocked;
            _pending++;
        }
        try
        {
            if (scheduler is null) return await save();
            return await Task.Factory.StartNew(save, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach, scheduler).Unwrap();
        }
        finally
        {
            lock (_gate)
            {
                if (--_pending == 0 && _closed) _drained.TrySetResult();
            }
        }
    }

    public async Task FlushAndCloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            if (_pending == 0) _drained.TrySetResult();
        }
        await _drained.Task;
        await save();
    }
}
