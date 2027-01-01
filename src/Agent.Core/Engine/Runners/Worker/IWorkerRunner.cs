using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Worker;

/// <summary>
/// 実行結果。生出力は文脈に入れず、要約と成果物の所在だけを返す前提。
/// Steps は Execute 中のツール呼び出しトレース（ワーカーの動き）で、エンジンが
/// 試行記録（CycleAttempt）へ移して保存する。トレースを持たない実装では null。
/// GoalInfeasibility は、実行冒頭でワーカーが「与えられたツールではゴール自体を
/// 実現できない」と申告した内容（Issue #27、#30 で再定義）。申告がある場合、その
/// ターンは作業ではなく申告であり、エンジンがプランナーの判断（ゴール修正／
/// スキル変更／却下）を仰いでから実行し直す。申告が効くのは実行冒頭だけであり、
/// 作業途中のゴール緩和には使えない（エンジン側で弾く）。
/// </summary>
public sealed record ExecutionResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> Evidence,
    TokenUsage Usage,
    IReadOnlyList<AttemptStep>? Steps = null,
    IReadOnlyList<CriteriaInfeasibilityDeclaration>? GoalInfeasibility = null);

/// <summary>
/// ワーカーの境界（Issue #53）。短期ゴールの実行を担う。
/// インスタンスは枠組みごとに作られ、生成時に GoalFramework 実体を受け取って
/// 保持する（取得は IFrameworkRunnerRegistry.WorkerFor）。枠組みは状態側で
/// in-place に書き換わるため、保持した参照から常に最新が見える。
/// セッション履歴の保存・復元・破棄は Runner ではなく組み立て側
/// （レジストリ）が所有し、破棄はレジストリ経由でセッション側へ届くため、
/// この境界には現れない。中止・エラー時は履歴を保存しないことで最後に
/// 保存できた状態が残る（無効化は無い）。
/// </summary>
public interface IWorkerRunner
{
    /// <summary>このワーカーが担当する枠組みの Id（生成時に固定）。</summary>
    string FrameworkId { get; }

    /// <summary>
    /// 短期ゴールを実行する（中位ループの内側）。
    /// feasibilityDirective が渡された場合は、ゴールの実現可能性の申告に対する
    /// プランナーの判断（却下の理由、修正後のゴール、変更後のスキルなど）を
    /// ワーカーへ伝える文面であり、プロンプトへそのまま載せる。
    /// 継続セッションを持つ実装では、同じ短期ゴールの再実行（上司応答の
    /// 「やり直し」や申告への判断後の実行）でも、次の短期ゴールでも、前回までの
    /// 作業文脈を引き継いで再開してよい（読み直しや再抽出の繰り返しを避けるため）。
    /// </summary>
    Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken);
}
