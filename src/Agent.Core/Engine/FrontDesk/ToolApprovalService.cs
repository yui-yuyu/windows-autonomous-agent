namespace Agent.Core.Engine.FrontDesk;

public enum ToolAccess { Deny, Allow, RequireApproval }
public enum ApprovalResponse { Reject, Cancel, Approve }

public sealed record ToolApprovalRequest(Guid Id, string ToolId, string Details, DateTimeOffset ExpiresAt);

/// <summary>
/// 上司役の応答専用の窓口。通常のチャット本文やモデル出力は承認として解釈しない。
/// 要求は実行ごとに発行し、再起動後に持ち越さない。
/// </summary>
public sealed class ToolApprovalService
{
    private sealed record Pending(ToolApprovalRequest Request, CancellationToken Token)
    {
        public TaskCompletionSource<ApprovalResponse> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<Guid, Pending> _pending = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeSpan _timeout;

    public ToolApprovalService(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromMinutes(5);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero);
    }

    public event Action? Changed;

    public IReadOnlyList<ToolApprovalRequest> Requests
    {
        get
        {
            lock (_pending)
                return _pending.Values.Where(p => !p.Answer.Task.IsCompleted && !p.Token.IsCancellationRequested)
                    .Select(p => p.Request).ToArray();
        }
    }

    public bool Respond(Guid id, ApprovalResponse response)
    {
        lock (_pending)
            return _pending.TryGetValue(id, out var p) && !p.Token.IsCancellationRequested
                && DateTimeOffset.UtcNow < p.Request.ExpiresAt && p.Answer.TrySetResult(response);
    }

    internal CancellationToken Stopping => _shutdown.Token;

    public void Stop() => _shutdown.Cancel();

    /// <summary>実行側で判定済みのポリシーを強制する。禁止操作は承認の対象にしない。</summary>
    public async Task EnforceAsync(ToolAccess access, string toolId, string details, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _shutdown.Token.ThrowIfCancellationRequested();
        if (access == ToolAccess.Allow) return;
        if (access != ToolAccess.RequireApproval)
            throw new InvalidOperationException($"ツール '{toolId}' の操作は禁止されています。");

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        wait.CancelAfter(_timeout);
        var request = new ToolApprovalRequest(Guid.NewGuid(), toolId, details, DateTimeOffset.UtcNow + _timeout);
        var pending = new Pending(request, wait.Token);
        lock (_pending) _pending.Add(request.Id, pending);
        ApprovalResponse answer;
        try
        {
            Changed?.Invoke();
            answer = await pending.Answer.Task.WaitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException($"ツール '{toolId}' の承認がタイムアウトしました。");
        }
        finally
        {
            lock (_pending) _pending.Remove(request.Id);
            Changed?.Invoke();
        }

        // 応答と中止が重なった場合、待機から戻るまでに届いた中止を優先する。
        token.ThrowIfCancellationRequested();
        _shutdown.Token.ThrowIfCancellationRequested();
        if (answer != ApprovalResponse.Approve)
        {
            var reason = answer == ApprovalResponse.Cancel ? "取り消されました" : "拒否されました";
            throw new InvalidOperationException($"ツール '{toolId}' の承認が{reason}。");
        }
    }
}
