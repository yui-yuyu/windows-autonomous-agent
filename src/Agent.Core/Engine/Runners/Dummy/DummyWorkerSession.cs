using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ワーカー文脈のダミーセッション管理（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyWorkerRunner へ注入される。
/// 実際の文脈は持たないが、枠組み＋長期ゴールの版に紐づく継続状態
/// （新規／同一ゴール継続／前ゴールから引き継ぎ）を追跡し、実行
/// サマリーの表示ラベルに使う。版上げ・破棄（アーカイブ）・無効化
/// （中止）で新規に戻る。保存ファイルは持たない。
/// </summary>
internal sealed class DummyWorkerSession : IWorkerSessionLifecycle
{
    private readonly GoalFramework _framework;

    internal string FrameworkId => _framework.Id;

    internal DummyWorkerSession(GoalFramework framework) => _framework = framework;

    private bool _hasContext;
    private int _contextGoalVersion;
    private string? _contextGoalId;

    /// <summary>
    /// 文脈の継続状態を判定して記録し、表示用ラベルを返す（Issue #29）。
    /// 長期ゴールの版が前回と合えば文脈引き継ぎ、合わなければ新規。
    /// </summary>
    internal string TrackContext(ShortTermGoal goal)
    {
        var label = _hasContext
                    && _contextGoalVersion == _framework.Goal.Version
            ? _contextGoalId == goal.Id
                ? "同一ゴールの文脈継続"
                : "前ゴールから文脈引き継ぎ"
            : "新規文脈";
        _hasContext = true;
        _contextGoalVersion = _framework.Goal.Version;
        _contextGoalId = goal.Id;
        return label;
    }

    private void ResetContext()
    {
        _hasContext = false;
        _contextGoalVersion = 0;
        _contextGoalId = null;
    }

    public Task DiscardAsync(CancellationToken cancellationToken = default)
    {
        ResetContext();
        return Task.CompletedTask;
    }

    public Task InvalidateAsync(CancellationToken cancellationToken = default)
    {
        // 中止時はメモリ上の文脈だけ落とす扱い（ダミーでは次回を新規文脈にする）
        ResetContext();
        return Task.CompletedTask;
    }
}
