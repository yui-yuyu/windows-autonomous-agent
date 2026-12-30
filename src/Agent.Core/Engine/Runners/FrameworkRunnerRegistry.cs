using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// IFrameworkRunnerRegistry の共通実装（Issue #53 続き）。
/// MAF／Dummy の組み立て側が、役割クラスとセッション管理の生成方法と
/// 「インスタンスが無い枠組みのワーカーセッション保存ファイルを消す方法」
/// を渡して使う。
///
/// 所有の形: セッション管理は Runner ではなくレジストリ（組み立て側）が
/// 所有する。ファクトリは枠組みごとにセッション管理と Runner の組を作り、
/// Runner へセッション管理を注入する。レジストリはその組を保持し、
/// アーカイブ時の破棄・中止時の無効化をセッション側へ直接届ける。
/// プランナーのセッションも同じ組で保持するが、アーカイブ時は
/// インスタンスを捨てるだけで保存ファイルは従来どおり残す。
///
/// プランナー／ワーカーは生成時に GoalFramework 実体を受け取って保持し、
/// 状態側の in-place な書き換え（ロードマップ、ゴール版、目的、枠組み
/// メモ）を参照経由で常に最新として見る。同じ枠組み Id で別の実体が
/// 渡された場合（状態の再読み込み等で実体が差し替わった場合）は、古い
/// 実体を保持した組を捨てて作り直す。セッションファイルは同じパス
/// なので、継続文脈は引き継がれる。
/// インスタンス生成は軽い（セッション復元やファイル生成は初回利用時まで
/// 行わない）ため、辞書のロックの中で行う。枠組み単位の直列化は各
/// セッション管理自身のロックが担い、将来の枠組み並行実行（Issue #12）を
/// 妨げない。
/// </summary>
internal sealed class FrameworkRunnerRegistry<TPlanner, TPlannerSession, TWorker, TWorkerSession>
    : IFrameworkRunnerRegistry
    where TPlanner : class, IPlannerRunner
    where TPlannerSession : class
    where TWorker : class, IWorkerRunner
    where TWorkerSession : class, IWorkerSessionLifecycle
{
    private readonly Func<GoalFramework, (TPlanner Planner, TPlannerSession Session)> _createPlanner;
    private readonly Func<GoalFramework, (TWorker Worker, TWorkerSession Session)> _createWorker;
    private readonly Func<string, CancellationToken, Task>? _discardAbsentWorkerSession;
    private readonly Dictionary<string, (GoalFramework Framework, TPlanner Planner, TPlannerSession Session)>
        _planners = new();
    private readonly Dictionary<string, (GoalFramework Framework, TWorker Worker, TWorkerSession Session)>
        _workers = new();
    private readonly object _lock = new();

    internal FrameworkRunnerRegistry(
        Func<GoalFramework, (TPlanner Planner, TPlannerSession Session)> createPlanner,
        Func<GoalFramework, (TWorker Worker, TWorkerSession Session)> createWorker,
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
                var (planner, session) = _createPlanner(framework);
                entry = (framework, planner, session);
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
                var (worker, session) = _createWorker(framework);
                entry = (framework, worker, session);
                _workers[framework.Id] = entry;
            }
            return entry.Worker;
        }
    }

    public async Task<bool> InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default)
    {
        TWorkerSession? session;
        lock (_lock)
        {
            session = _workers.TryGetValue(frameworkId, out var entry)
                ? entry.Session
                : null;
        }
        if (session is null)
        {
            return false;
        }
        await session.InvalidateAsync(cancellationToken);
        return true;
    }

    public async Task DiscardFrameworkAsync(
        GoalFramework framework, CancellationToken cancellationToken = default)
    {
        TWorkerSession? workerSession;
        lock (_lock)
        {
            // プランナーは組を捨てるだけ（保存ファイルは従来どおり残す）
            _planners.Remove(framework.Id);
            workerSession = _workers.Remove(framework.Id, out var entry)
                ? entry.Session
                : null;
        }
        if (workerSession is not null)
        {
            await workerSession.DiscardAsync(cancellationToken);
        }
        else if (_discardAbsentWorkerSession is not null)
        {
            // このプロセスで一度も実行していない枠組みでも、保存ファイルが
            // 残っていれば消す（ランナーもセッションも生成しない）
            await _discardAbsentWorkerSession(framework.Id, cancellationToken);
        }
    }
}
