using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Maf;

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
            ProjectResult,
            cancellationToken);
    }

    private static ExecutionResult ProjectResult(
        WorkerSession.PreparedSession prepared, ObservedAgentRun run)
    {
        var steps = prepared.Recorder.Steps.ToList();
        if (run.CompactionDetected)
        {
            // 圧縮は呼び出しの冒頭で起きるため、ステップ列の先頭にマーカーを置く
            steps.Insert(0, CompactionMarker.CreateStep(
                run.CompactionSummaryInputTokens, run.PostCompactionInputTokens));
        }
        var text = AgentResponseText.ExtractFinalText(run.Response);
        var parsed = TryParseExecutionResponse(text);
        // パース不能な実行結果は「失敗」として返し、確認待ちへ倒す。
        // usage と steps の合流（ExecutionResult の組み立て）はここで行う
        return parsed is null
            ? new ExecutionResult(
                Succeeded: false,
                Summary: $"実行結果の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}",
                Evidence: Array.Empty<string>(),
                Usage: run.Usage,
                Steps: steps)
            : new ExecutionResult(
                parsed.Succeeded, parsed.Summary, parsed.Evidence,
                run.Usage, steps, parsed.Declarations);
    }

    /// <summary>
    /// 実行応答（JSON）の解釈結果。usage や steps は含まない
    /// （ExecutionResult への組み立ては呼び出し側が行う）。
    /// </summary>
    private sealed record ParsedExecutionResponse(
        bool Succeeded,
        string Summary,
        IReadOnlyList<string> Evidence,
        IReadOnlyList<CriteriaInfeasibilityDeclaration>? Declarations);

    /// <summary>実行応答（JSON）をパースする。解釈できなければ null。</summary>
    private static ParsedExecutionResponse? TryParseExecutionResponse(string text)
    {
        var dto = MafJson.Parse<ExecutionDto>(text);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Summary)
            || dto.Evidence.Any(item => item is null)
            || dto.InfeasibleGoal?.Any(InvalidDeclaration) == true
            || dto.InfeasibleCriteria?.Any(InvalidDeclaration) == true)
        {
            return null;
        }
        var declarations = (dto.InfeasibleGoal ?? dto.InfeasibleCriteria)?
            .Select(d => new CriteriaInfeasibilityDeclaration
            {
                Criterion = (d.Target ?? d.Criterion)!.Trim(),
                Reason = d.Reason?.Trim() ?? string.Empty,
            })
            .ToList();
        return new ParsedExecutionResponse(
            dto.Succeeded, dto.Summary, dto.Evidence,
            declarations is { Count: > 0 } ? declarations : null);
    }

    private static bool InvalidDeclaration(InfeasibleGoalDto? declaration) =>
        declaration is null || string.IsNullOrWhiteSpace(declaration.Target ?? declaration.Criterion)
        || string.IsNullOrWhiteSpace(declaration.Reason);

    private sealed class ExecutionDto
    {
        public required bool Succeeded { get; set; }
        public required string Summary { get; set; }
        public required List<string> Evidence { get; set; }
        /// <summary>ゴールの実現可能性の申告（Issue #27、#30 で再定義）。申告が無い通常の実行では null／空。</summary>
        public List<InfeasibleGoalDto>? InfeasibleGoal { get; set; }
        /// <summary>旧形式の申告フィールド（互換のため受ける）。</summary>
        public List<InfeasibleGoalDto>? InfeasibleCriteria { get; set; }
    }

    private sealed class InfeasibleGoalDto
    {
        public string? Target { get; set; }
        /// <summary>旧形式のフィールド名（互換のため受ける）。</summary>
        public string? Criterion { get; set; }
        public string? Reason { get; set; }
    }
}
