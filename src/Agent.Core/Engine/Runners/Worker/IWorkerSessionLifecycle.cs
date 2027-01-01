namespace Agent.Core.Engine.Runners.Worker;

/// <summary>
/// ワーカー継続セッションのライフサイクル（Issue #53 続き）。
/// セッション管理は Runner ではなく組み立て側（レジストリ）が所有し、
/// アーカイブ時の破棄はレジストリ経由でここへ届く。中止・エラー時は
/// 履歴を保存しないことで最後に保存できた状態が残るため、無効化は無い。
/// エンジン側へはこの型も MAF の型も漏らさない。
/// </summary>
internal interface IWorkerSessionLifecycle
{
    /// <summary>
    /// セッション履歴を破棄する（保存ファイルの削除）。
    /// 枠組みのアーカイブ時にレジストリから呼ばれる。
    /// </summary>
    Task DiscardAsync(CancellationToken cancellationToken = default);
}
