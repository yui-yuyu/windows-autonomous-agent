using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// IFrameworkRunnerRegistry の共通実装（Issue #53 続き）。
/// MAF／Dummy の組み立て側が、役割クラスの生成方法と「インスタンスが無い
/// 枠組みのワーカーセッション保存ファイルを消す方法」を渡して使う。
/// インスタンス生成は軽い（セッション復元やファイル生成は初回利用時まで
/// 行わない）ため、辞書のロックの中で行う。枠組み単位の直列化は各
/// ランナー自身のロックが担い、将来の枠組み並行実行（Issue #12）を
/// 妨げない。
/// </summary>
internal sealed class FrameworkRunnerRegistry<TPlanner, TWorker> : IFrameworkRunnerRegistry
    where TPlanner : class, IPlannerRunner
    where TWorker : class, IWorkerRunner
{
    private readonly Func<string, TPlanner> _createPlanner;
    private readonly Func<string, TWorker> _createWorker;
    private readonly Func<string, CancellationToken, Task>? _discardAbsentWorkerSession;
    private readonly Dictionary<string, TPlanner> _planners = new();
    private readonly Dictionary<string, TWorker> _workers = new();
    private readonly object _lock = new();

    internal FrameworkRunnerRegistry(
        Func<string, TPlanner> createPlanner,
        Func<string, TWorker> createWorker,
        Func<string, CancellationToken, Task>? discardAbsentWorkerSession = null)
    {
        _createPlanner = createPlanner;
        _createWorker = createWorker;
        _discardAbsentWorkerSession = discardAbsentWorkerSession;
    }

    public IPlannerRunner PlannerFor(GoalFramework framework)
    {
        lock (_lock)
        {
            if (!_planners.TryGetValue(framework.Id, out var planner))
            {
                planner = _createPlanner(framework.Id);
                _planners[framework.Id] = planner;
            }
            return planner;
        }
    }

    public IWorkerRunner WorkerFor(GoalFramework framework)
    {
        lock (_lock)
        {
            if (!_workers.TryGetValue(framework.Id, out var worker))
            {
                worker = _createWorker(framework.Id);
                _workers[framework.Id] = worker;
            }
            return worker;
        }
    }

    public bool TryGetWorker(string frameworkId, out IWorkerRunner? worker)
    {
        lock (_lock)
        {
            if (_workers.TryGetValue(frameworkId, out var existing))
            {
                worker = existing;
                return true;
            }
        }
        worker = null;
        return false;
    }

    public async Task DiscardFrameworkAsync(
        GoalFramework framework, CancellationToken cancellationToken = default)
    {
        TWorker? worker;
        lock (_lock)
        {
            // プランナーはインスタンスを捨てるだけ（保存ファイルは従来どおり残す）
            _planners.Remove(framework.Id);
            _workers.Remove(framework.Id, out worker);
        }
        if (worker is not null)
        {
            await worker.DiscardSessionAsync(cancellationToken);
        }
        else if (_discardAbsentWorkerSession is not null)
        {
            // このプロセスで一度も実行していない枠組みでも、保存ファイルが
            // 残っていれば消す（ランナーは生成しない）
            await _discardAbsentWorkerSession(framework.Id, cancellationToken);
        }
    }
}
