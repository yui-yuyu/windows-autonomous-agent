using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ワーカー文脈のダミーセッション履歴（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyWorkerRunner へ注入される。
/// 実際の文脈は持たないが、枠組み＋長期ゴールの版に紐づく継続状態
/// （新規／同一ゴール継続／前ゴールから引き継ぎ）を「保存済みの状態」
/// として持ち、実行ごとに読み込み→実行→保存の形で回す。実行中に
/// 中止・エラーで保存しなければ、最後に保存できた状態が残る。
/// 版上げ・破棄（アーカイブ）で新規に戻る。保存ファイルは持たない。
/// 枠組み単位の直列化はこのクラスのロックが担う。
/// </summary>
internal sealed class DummyWorkerSession : IWorkerSessionLifecycle
{
    private readonly GoalFramework _framework;
    private readonly SemaphoreSlim _lock = new(1, 1);

    internal string FrameworkId => _framework.Id;

    internal DummyWorkerSession(GoalFramework framework) => _framework = framework;

    // 保存済みの継続状態（本物の保存ファイルに相当。実行中は書き換えない）
    private bool _savedHasContext;
    private int _savedGoalVersion;
    private string? _savedGoalId;

    /// <summary>実行区間（読み込み→実行→保存）を枠組み単位で直列化する。</summary>
    internal async Task<T> RunSerializedAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 保存済みの継続状態から表示用ラベルを判定する（Issue #29）。
    /// 長期ゴールの版が保存分と合えば文脈引き継ぎ、合わなければ新規。
    /// 読み込みだけでは保存済みの状態は書き換えない。
    /// </summary>
    internal string LoadContextLabel(ShortTermGoal goal) =>
        _savedHasContext && _savedGoalVersion == _framework.Goal.Version
            ? _savedGoalId == goal.Id
                ? "同一ゴールの文脈継続"
                : "前ゴールから文脈引き継ぎ"
            : "新規文脈";

    /// <summary>実行後の継続状態を保存する（本物の履歴保存に相当）。</summary>
    internal void SaveContext(ShortTermGoal goal)
    {
        _savedHasContext = true;
        _savedGoalVersion = _framework.Goal.Version;
        _savedGoalId = goal.Id;
    }

    public async Task DiscardAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            _savedHasContext = false;
            _savedGoalVersion = 0;
            _savedGoalId = null;
        }
        finally
        {
            _lock.Release();
        }
    }
}
