using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Worker.Maf;

/// <summary>
/// ワーカー（短期ゴールの実行）の MAF 実装。インスタンスは枠組みごとに
/// 作られ、生成時に GoalFramework 実体が固定される（Issue #53 続き）。
/// セッション履歴の保存・復元・破棄は所有者である組み立て側
/// （レジストリ）が作った WorkerSession が担い、ここへ注入される。
/// WorkerSession に１ターンの実行と応答の解釈を渡す。
/// </summary>
internal sealed class WorkerRunner : IWorkerRunner
{
    private readonly WorkerTurnExecutor _turnExecutor;
    private readonly KnowledgeDistributor _distributor;
    private readonly WorkerSession _session;

    public string FrameworkId => _session.FrameworkId;

    internal WorkerRunner(
        WorkerTurnExecutor turnExecutor,
        KnowledgeDistributor distributor, WorkerSession session)
    {
        _turnExecutor = turnExecutor;
        _distributor = distributor;
        _session = session;
    }

    /// <summary>
    /// 短期ゴールを実行する。ワーカーの継続セッションは枠組み＋長期ゴールの版に
    /// 紐づき、同じゴールの再実行でも次の短期ゴールでも前回までの作業文脈を
    /// 引き継いで再開する（Issue #29）。feasibilityDirective はゴールの実現可能性の
    /// 申告への判断（却下理由・修正後のゴールなど）を添える指示で、プロンプトへ
    /// そのまま載せる（Issue #27、#30 で再定義）。
    /// 実行中にエラーが出たら、単発セッションで無理に続けず、履歴を保存せずに
    /// 例外を上へ返す（エンジンのエラー停止・報告に委ねる。副作用のある
    /// 実行を最初からやり直すと二重書き込みになるため。Issue #53 続き）。
    /// </summary>
    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.WorkerExecuteNew.BeginTimingScope();
        return await _session.RunTurnAsync(
            goal,
            (prepared, distribution, token) =>
            {
                var knowledgeSection = _distributor.KnowledgeSectionFor(
                    KnowledgeRole.Worker, distribution, prepared.GoalVersion);
                return _turnExecutor.ExecuteAsync(
                    prepared, goal, feasibilityDirective, knowledgeSection,
                    distribution.Forget, token);
            },
            WorkerResponseParser.ProjectResult,
            cancellationToken);
    }
}
