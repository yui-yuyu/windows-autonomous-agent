using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.Worker;

/// <summary>
/// ワーカー文脈のダミーセッション履歴（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyWorkerSessionMiddleware へ注入される。
/// 実際の文脈は持たないが、枠組み＋長期ゴールの版に紐づく継続状態
/// （新規／同一ゴール継続／前ゴールから引き継ぎ）を「保存済みの状態」
/// として持ち、実行ごとに読み込み→実行→保存の形で回す。実行中に
/// 中止・エラーで保存しなければ、最後に保存できた状態が残る。
/// 版上げは次ゴール扱い、破棄後は新規に戻る。保存ファイルは持たない。
/// 枠組み単位の直列化はこのクラスのロックが担う。
/// </summary>
internal sealed class DummyWorkerSession : IWorkerSessionLifecycle
{
    private readonly GoalFramework _framework;
    internal SessionGate Gate { get; } = new();

    internal string FrameworkId => _framework.Id;

    internal DummyWorkerSession(GoalFramework framework)
    {
        _framework = framework;
    }

    // 保存済みの継続状態（本物の保存ファイルに相当。実行中は書き換えない）
    private bool _savedHasContext;
    private int _savedGoalVersion;
    private string? _savedGoalId;

    internal sealed record PreparedSession(AgentCallKind Kind, string ContextLabel, int GoalVersion);

    /// <summary>
    /// 保存済みの継続状態から呼び出し種別と表示用ラベルを判定する（Issue #29）。
    /// 版上げでは前ゴールの文脈を引き継ぎ、巻き戻しでは新規。
    /// 読み込みだけでは保存済みの状態は書き換えない。
    /// </summary>
    internal PreparedSession LoadContext(ShortTermGoal goal) =>
        _savedHasContext && _savedGoalVersion <= _framework.Goal.Version
            ? _savedGoalVersion == _framework.Goal.Version && _savedGoalId == goal.Id
                ? new(AgentCallKind.WorkerExecuteSameGoal, "同一ゴールの文脈継続", _framework.Goal.Version)
                : new(AgentCallKind.WorkerExecuteNextGoal, "前ゴールから文脈引き継ぎ", _framework.Goal.Version)
            : new(AgentCallKind.WorkerExecuteNew, "新規文脈", _framework.Goal.Version);

    /// <summary>実行後の継続状態を保存する（本物の履歴保存に相当）。</summary>
    internal void SaveContext(ShortTermGoal goal)
    {
        _savedHasContext = true;
        _savedGoalVersion = _framework.Goal.Version;
        _savedGoalId = goal.Id;
    }

    public Task DiscardAsync(CancellationToken cancellationToken = default) =>
        Gate.RunAsync(() =>
        {
            Gate.Distribution.Forget();
            _savedHasContext = false;
            _savedGoalVersion = 0;
            _savedGoalId = null;
            return Task.CompletedTask;
        }, cancellationToken);
}
