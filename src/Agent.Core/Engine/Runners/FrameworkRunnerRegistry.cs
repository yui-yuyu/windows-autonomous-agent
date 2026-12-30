using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// IFrameworkRunnerRegistry の共通実装（Issue #53 続き）。
/// MAF／Dummy の組み立て側が、役割クラスの生成方法と「インスタンスが無い
/// 枠組みのワーカーセッション保存ファイルを消す方法」を渡して使う。
/// プランナー／ワーカーは生成時に GoalFramework 実体を受け取って保持し、
/// 状態側の in-place な書き換え（ロードマップ、ゴール版、目的、枠組み
/// メモ）を参照経由で常に最新として見る。同じ枠組み Id で別の実体が
/// 渡された場合（状態の再読み込み等で実体が差し替わった場合）は、古い
/// 実体を保持したインスタンスを捨てて作り直す。セッションファイルは
/// 同じパスなので、継続文脈は引き継がれる。
/// インスタンス生成は軽い（セッション復元やファイル生成は初回利用時まで
/// 行わない）ため、辞書のロックの中で行う。枠組み単位の直列化は各
/// ランナー自身のロックが担い、将来の枠組み並行実行（Issue #12）を
/// 妨げない。
/// </summary>
internal sealed class FrameworkRunnerRegistry<TPlanner, TWorker> : IFrameworkRunnerRegistry
    where TPlanner : class, IPlannerRunner
    where TWorker : class, IWorkerRunner
{
    private readonly Func<GoalFramework, TPlanner> _createPlanner;
    private readonly Func<GoalFramework, TWorker> _createWorker;
    private readonly Func<string, CancellationToken, Task>? _discardAbsentWorkerSession;
    private readonly Dictionary<string, (GoalFramework Framework, TPlanner Planner)> _planners = new();
    private readonly Dictionary<string, (GoalFramework Framework, TWorker Worker)> _workers = new();
    private readonly object _lock = new();

    internal FrameworkRunnerRegistry(
        Func<GoalFramework, TPlanner> createPlanner,
        Func<GoalFramework, TWorker> createWorker,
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
            if (!_planners.TryGetValue(framework.Id, out var entry)
                || !ReferenceEquals(entry.Framework, framework))
            {
                entry = (framework, _createPlanner(framework));
                _planners[framework.Id] = entry;
            }
            return entry.Planner;
        }
    }

    public IWorkerRunner WorkerFor(GoalFramework framework)
    {
        lock (_lock)
        {
            if (!_workers.TryGetValue(framework.Id, out var entry)
                || !ReferenceEquals(entry.Framework, framework))
            {
                entry = (framework, _createWorker(framework));
                _workers[framework.Id] = entry;
            }
            return entry.Worker;
        }
    }

    public bool TryGetWorker(string frameworkId, out IWorkerRunner? worker)
    {
        lock (_lock)
        {
            if (_workers.TryGetValue(frameworkId, out var entry))
            {
                worker = entry.Worker;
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
            worker = _workers.Remove(framework.Id, out var entry) ? entry.Worker : null;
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
