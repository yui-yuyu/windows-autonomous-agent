using Agent.Core.Models;

namespace Agent.Core.Engine.Runners;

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

/// <summary>ワーカーの境界（Issue #53）。短期ゴールの実行と継続セッション管理を担う。</summary>
public interface IWorkerRunner
{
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
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken);

    /// <summary>
    /// ワーカーの継続セッションを破棄する（Issue #29 で枠組み単位の継続へ変更）。
    /// ワーカー文脈は短期ゴールをまたいで維持されるため、方向確認や確認応答で
    /// ゴールが閉じても破棄しない。破棄するのは枠組みのアーカイブ時で、
    /// その場合は goalId に null を渡して枠組みのセッション全体を破棄する。
    /// goalId を指定した場合は、そのゴールに紐づくセッションだけを破棄する
    /// （別のゴールの文脈は触らない）。長期ゴールの版が上がった場合は、
    /// セッションの紐づけ（枠組み＋版）不一致として実行側で作り直される。
    /// 継続セッションを持たない実装では何もしなくてよい。
    /// </summary>
    Task DiscardWorkerSessionAsync(
        string frameworkId, string? goalId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// 実行の中止時に、その枠組みのワーカーセッションをメモリ上だけ無効化する
    /// （Issue #29）。中断されたターンは履歴が中途半端になりうるため、次回は
    /// 最後に保存できた状態から復元し直す。保存ファイルは消さない。
    /// 継続セッションを持たない実装では何もしなくてよい。
    /// </summary>
    Task InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
