using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// ワーカー（短期ゴールの実行）の MAF 実装。インスタンスは枠組みごとに
/// 作られ、生成時に GoalFramework 実体が固定される（Issue #53 続き）。
/// セッション履歴の保存・復元・破棄は所有者である組み立て側
/// （レジストリ）が作った WorkerSession が担い、ここへ注入される。
/// 文面（エージェント指示文と kind で切り替わるターンプロンプト）は
/// Prompts/WorkerPrompts が持つ。エージェントは実行ごとに組み立て、
/// Runner は履歴の読み込み→実行→保存の区間を直列化して回し、材料を
/// WorkerPrompts へ渡してターンプロンプトを受け取り、実行・結果解釈
/// だけを行う。
/// 共有基盤（クライアント、計測、ナレッジ配布）は MafAgentRuntime を
/// 全インスタンスで共有する。
/// </summary>
internal sealed class WorkerRunner : IWorkerRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly WorkerSession _session;

    public string FrameworkId => _framework.Id;

    internal WorkerRunner(
        MafAgentRuntime runtime, GoalFramework framework,
        WorkerSession session)
    {
        _runtime = runtime;
        _framework = framework;
        _session = session;
    }

    /// <summary>
    /// 短期ゴールを実行する。ワーカーの継続セッションは枠組み＋長期ゴールの版に
    /// 紐づき、同じゴールの再実行でも次の短期ゴールでも前回までの作業文脈を
    /// 引き継いで再開する（Issue #29）。feasibilityDirective はゴールの実現可能性の
    /// 申告への判断（却下理由・修正後のゴールなど）を添える指示で、プロンプトへ
    /// そのまま載せる（Issue #27、#30 で再定義）。
    /// エラーが出たら、単発セッションで無理に続けず、履歴を保存せずに
    /// 例外を上へ返す（エンジンのエラー停止・報告に委ねる。副作用のある
    /// 実行を最初からやり直すと二重書き込みになるため。Issue #53 続き）。
    /// </summary>
    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        using var timingScope = AgentCallKind.WorkerExecuteNew.BeginTimingScope();
        return await _session.RunSerializedAsync(async () =>
        {
            try
            {
                return await ExecuteWithSessionAsync(
                    goal, feasibilityDirective, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 履歴は保存しないため、次回は最後に保存できた状態から再開する。
                // ナレッジは次回に全文を配り直す
                _session.ForgetKnowledgeDistribution();
                _runtime.Observer.OnDiagnosticLog(
                    $"ワーカーの実行でエラーのため、実行を止めます: {ex.Message}");
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// エージェントを組み立て、保存ファイルから履歴を読み込んで実行する。
    /// 履歴が新規なら初回ターンのフルプロンプト、同じゴールの継続なら
    /// やり直しや申告への判断を伝える継続メッセージ、次のゴールなら文脈
    /// 引き継ぎを前提に新しいゴールを提示するメッセージで再開する。
    /// 実行後は履歴を保存する。セッション種別は呼び出し種別へ対応付けて
    /// 観測側へ渡し、ログ上で区別できるようにする。
    /// </summary>
    private async Task<ExecutionResult> ExecuteWithSessionAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        var prepared = await _session.LoadAsync(goal, cancellationToken);
        var kind = prepared.Kind;
        var recorder = prepared.Recorder;
        recorder.BeginNewAttempt();
        var knowledgeSection = _runtime.KnowledgeSectionFor(
            KnowledgeRole.Worker, _session.KnowledgeKey);
        var purposeSection = MafPromptSections.PurposeSection(
            _runtime.Settings, _framework);
        var workFoldersLine = _runtime.Settings.ResolvedWorkFolders.PromptLine();
        var prompt = kind switch
        {
            WorkerSessionKind.New => WorkerPrompts.BuildFullTurnPrompt(
                _framework, goal, prepared.ToolNotes, purposeSection,
                workFoldersLine, knowledgeSection, feasibilityDirective),
            WorkerSessionKind.SameGoal => WorkerPrompts.BuildContinuationTurnPrompt(
                goal, knowledgeSection, feasibilityDirective),
            _ => WorkerPrompts.BuildNextGoalTurnPrompt(
                _framework, goal, prepared.ToolNotes, purposeSection,
                workFoldersLine, knowledgeSection, feasibilityDirective),
        };
        ObservedAgentRun run;
        try
        {
            run = await _runtime.Executor.RunObservedAsync(
                prepared.Agent, prepared.Session, prompt,
                kind.ToAgentCallKind(),
                WorkerPrompts.CompactionMarker, CompactionRole.Worker,
                includeScopeTotal: true, cancellationToken,
                // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
                onCompactionDetected: _ => _session.ForgetKnowledgeDistribution());
        }
        catch (OperationCanceledException)
        {
            // 中断されたターンは履歴が中途半端になりうるため保存せず、
            // 次回は最後に保存できた状態から読み込み直す。
            // ナレッジは次回に全文を配り直す
            _session.ForgetKnowledgeDistribution();
            throw;
        }
        await _session.SaveAsync(prepared, goal, cancellationToken);
        var steps = recorder.Steps.ToList();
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
        if (dto is null)
        {
            return null;
        }
        var declarations = (dto.InfeasibleGoal ?? dto.InfeasibleCriteria)?
            .Where(d => !string.IsNullOrWhiteSpace(d.Target ?? d.Criterion))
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

    private sealed class ExecutionDto
    {
        public bool Succeeded { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Evidence { get; set; } = new();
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
