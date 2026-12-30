namespace Agent.Core.Engine.Runners;

/// <summary>
/// ワーカー継続セッションのライフサイクル（Issue #53 続き）。
/// セッション管理は Runner ではなく組み立て側（レジストリ）が所有し、
/// アーカイブ時の破棄・中止時の無効化はレジストリ経由でここへ届く。
/// エンジン側へはこの型も MAF の型も漏らさない。
/// </summary>
internal interface IWorkerSessionLifecycle
{
    /// <summary>
    /// セッションを破棄する（メモリと保存ファイルの両方）。
    /// 枠組みのアーカイブ時にレジストリから呼ばれる。
    /// </summary>
    Task DiscardAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// セッションをメモリ上だけ無効化する（保存ファイルは残す）。
    /// 実行の中止時にレジストリから呼ばれる。
    /// </summary>
    Task InvalidateAsync(CancellationToken cancellationToken = default);
}
