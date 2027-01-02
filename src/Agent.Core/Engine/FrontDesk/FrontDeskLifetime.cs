namespace Agent.Core.Engine.FrontDesk;

/// <summary>常駐ループと、再開・画面・イベントから直接入る処理を一緒に停止する。</summary>
internal sealed class FrontDeskLifetime
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _drained = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    private Task _worker = Task.CompletedTask;
    private Task? _stop;

    public bool IsStopping => _shutdown.IsCancellationRequested;

    public Operation Enter(CancellationToken caller)
    {
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _shutdown.Token);
            _active++;
            return new Operation(this, linked);
        }
    }

    internal sealed class Operation(FrontDeskLifetime owner, CancellationTokenSource linked)
        : IDisposable
    {
        public CancellationToken Token => linked.Token;

        public void Dispose()
        {
            linked.Dispose();
            owner.Leave();
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            if (--_active == 0 && _shutdown.IsCancellationRequested)
                _drained.TrySetResult();
        }
    }

    public void Start(Func<CancellationToken, Task> run)
    {
        lock (_gate)
        {
            if (!_shutdown.IsCancellationRequested && _worker.IsCompleted)
                _worker = Task.Run(() => run(_shutdown.Token));
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            // CancelAsync は同期的に受付を閉じ、コールバックはロック外で実行する。
            return _stop ??= Task.WhenAll(_shutdown.CancelAsync(), _worker,
                _active == 0 ? Task.CompletedTask : _drained.Task);
        }
    }
}
