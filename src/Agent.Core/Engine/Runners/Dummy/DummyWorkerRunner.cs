using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ワーカーのダミー実装（決定的な再現ルールは DummyAgentRunner 参照）。
/// 本物と同じく枠組みごとのインスタンスで、生成時に GoalFramework 実体が固定される。
/// 文脈の継続状態は所有者である組み立て側（レジストリ）が作った
/// DummyWorkerSession が保存済みの状態として持ち、実行ごとに
/// 読み込み→実行→保存の形で回す（Issue #53 続き）。
/// </summary>
internal sealed class DummyWorkerRunner : IWorkerRunner
{
    private readonly IAgentCallObserver _observer;
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyWorkerTurnExecutor _turnExecutor;
    private readonly GoalFramework _framework;
    private readonly DummyWorkerSession _session;

    public string FrameworkId => _framework.Id;

    internal DummyWorkerRunner(
        IAgentCallObserver observer, KnowledgeDistributor distributor,
        DummyWorkerTurnExecutor turnExecutor, GoalFramework framework,
        DummyWorkerSession session)
    {
        _observer = observer;
        _distributor = distributor;
        _turnExecutor = turnExecutor;
        _framework = framework;
        _session = session;
    }

    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken) =>
        await _session.RunSerializedAsync(() =>
        {
            // 中止時は保存しないため、最後に保存できた継続状態が残る
            cancellationToken.ThrowIfCancellationRequested();
            var (kind, contextLabel) = _session.LoadContext(goal);
            var knowledgeSection = _distributor.KnowledgeSectionFor(
                KnowledgeRole.Worker, _session.Distribution, _framework.Goal.Version);
            var result = _turnExecutor.Execute(
                goal, feasibilityDirective, kind, contextLabel, knowledgeSection.Length);
            _session.SaveContext(goal);
            // 作業を始めず申告だけを返した場合は完了通知を出さない
            if (result.GoalInfeasibility is null)
            {
                NotifyCompleted();
            }
            return Task.FromResult(result);
        }, cancellationToken);

    private void NotifyCompleted()
    {
        // ダミーは API を呼ばない（使用量 0）。ライブ更新の配線確認のため完了通知だけ出す
        try
        {
            _observer.OnApiCallCompleted(TokenUsage.Zero);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }
}
