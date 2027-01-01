using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Worker.Dummy;

/// <summary>
/// ワーカー文脈のダミーセッション履歴（Issue #53 続き）。本物と同じく
/// 所有者は組み立て側（レジストリ）で、DummyWorkerRunner へ注入される。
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
    private readonly SessionGate _gate = new();

    internal string FrameworkId => _framework.Id;

    private readonly AgentSettings _settings;
    private readonly ToolSetup? _toolSetup;

    internal DummyWorkerSession(GoalFramework framework, AgentSettings settings, ToolSetup? toolSetup)
    {
        _framework = framework;
        _settings = settings;
        _toolSetup = toolSetup;
    }

    // 保存済みの継続状態（本物の保存ファイルに相当。実行中は書き換えない）
    private bool _savedHasContext;
    private int _savedGoalVersion;
    private string? _savedGoalId;

    internal sealed record PreparedSession(AgentCallKind Kind, string ContextLabel);

    /// <summary>
    /// 継続状態の読み込みから保存までを枠組み単位で直列化する。
    /// ダミーのステップは実行ごとに作るため、記録器の初期化は要らない。
    /// </summary>
    internal Task<ExecutionResult> RunTurnAsync(
        ShortTermGoal goal,
        Func<PreparedSession, KnowledgeDistributionState, CancellationToken, Task<ExecutionResult>> execute,
        Func<PreparedSession, ExecutionResult, ExecutionResult> projectResult,
        CancellationToken cancellationToken) =>
        _gate.RunAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = WorkerToolSelection.Resolve(goal, _settings.ResolvedSkillsRoot, _toolSetup);
            if (selection.Infeasibility is { } declaration)
            {
                return declaration;
            }
            var prepared = LoadContext(goal);
            var result = await execute(prepared, _gate.Distribution, cancellationToken);
            var projected = projectResult(prepared, result);
            cancellationToken.ThrowIfCancellationRequested();
            SaveContext(goal);
            return projected;
        }, cancellationToken);

    /// <summary>
    /// 保存済みの継続状態から呼び出し種別と表示用ラベルを判定する（Issue #29）。
    /// 版上げでは前ゴールの文脈を引き継ぎ、巻き戻しでは新規。
    /// 読み込みだけでは保存済みの状態は書き換えない。
    /// </summary>
    private PreparedSession LoadContext(ShortTermGoal goal) =>
        _savedHasContext && _savedGoalVersion <= _framework.Goal.Version
            ? _savedGoalVersion == _framework.Goal.Version && _savedGoalId == goal.Id
                ? new(AgentCallKind.WorkerExecuteSameGoal, "同一ゴールの文脈継続")
                : new(AgentCallKind.WorkerExecuteNextGoal, "前ゴールから文脈引き継ぎ")
            : new(AgentCallKind.WorkerExecuteNew, "新規文脈");

    /// <summary>実行後の継続状態を保存する（本物の履歴保存に相当）。</summary>
    private void SaveContext(ShortTermGoal goal)
    {
        _savedHasContext = true;
        _savedGoalVersion = _framework.Goal.Version;
        _savedGoalId = goal.Id;
    }

    public Task DiscardAsync(CancellationToken cancellationToken = default) =>
        _gate.RunAsync(() =>
        {
            _gate.Distribution.Forget();
            _savedHasContext = false;
            _savedGoalVersion = 0;
            _savedGoalId = null;
            return Task.CompletedTask;
        }, cancellationToken);
}
