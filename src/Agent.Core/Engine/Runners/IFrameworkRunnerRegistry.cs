using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// 枠組みごとのプランナー／ワーカーの生成・保持（Issue #53 続き）。
/// プランナーとワーカーは枠組みごとにインスタンスを持ち、生成時に
/// GoalFramework 実体を受け取って保持する（メソッド引数では渡さない）。
/// 利用側はここから対象枠組みのランナーを
/// 取得して使い、セッション破棄・無効化はそのインスタンスへ引数なしで
/// 指示する（どの枠組みかはインスタンス自身が知っている）。
/// 同じ枠組みに対しては同じインスタンスが返るため、継続セッションの
/// 文脈は枠組みごとに保たれ、別枠組みの文脈と混ざらない。同じ Id で
/// 別の実体が渡された場合は、古い実体を保持したインスタンスを作り直す。
/// </summary>
public interface IFrameworkRunnerRegistry
{
    /// <summary>その枠組みのプランナーを取得する（無ければ作る）。</summary>
    IPlannerRunner PlannerFor(GoalFramework framework);

    /// <summary>その枠組みのワーカーを取得する（無ければ作る）。</summary>
    IWorkerRunner WorkerFor(GoalFramework framework);

    /// <summary>
    /// 既に作られている場合だけ、その枠組みのワーカーを返す（作らない）。
    /// 中止時のセッション無効化のように、無ければ何もしなくてよい場面で使う。
    /// </summary>
    bool TryGetWorker(string frameworkId, out IWorkerRunner? worker);

    /// <summary>
    /// 枠組みのアーカイブ時に呼ぶ。その枠組みのプランナー／ワーカーを
    /// レジストリから外し、ワーカーの継続セッション（メモリと保存ファイル）
    /// を破棄する。インスタンスがまだ作られていない枠組みでは、ランナーを
    /// 新規生成せずに保存ファイルの削除だけを行う。プランナーの保存ファイルは
    /// 従来どおり残す（メモリ上のインスタンスだけ捨てる）。
    /// </summary>
    Task DiscardFrameworkAsync(
        GoalFramework framework, CancellationToken cancellationToken = default);
}
