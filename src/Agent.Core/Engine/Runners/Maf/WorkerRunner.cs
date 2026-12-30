using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// ワーカー（短期ゴールの実行）の MAF 実装。インスタンスは枠組みごとに
/// 作られ、生成時に GoalFramework 実体が固定される（Issue #53 続き）。
/// 継続セッションの管理（保存・復元・作り直し・破棄）は所有者である
/// 組み立て側（レジストリ）が作った WorkerSession が担い、ここへ注入
/// される。Runner は実行のたびにセッションのリースを借りて「用意して」
/// と頼み、プロンプト組み立て・実行・結果解釈だけを行う。
/// 共有基盤（クライアント、計測、ナレッジ配布）は MafAgentRuntime を
/// 全インスタンスで共有する。
/// </summary>
internal sealed class WorkerRunner : IWorkerRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly WorkerSession _session;
    private readonly WorkerAgentFactory _agentFactory;

    public string FrameworkId => _framework.Id;

    internal WorkerRunner(
        MafAgentRuntime runtime, GoalFramework framework,
        WorkerSession session, WorkerAgentFactory agentFactory)
    {
        _runtime = runtime;
        _framework = framework;
        _session = session;
        _agentFactory = agentFactory;
    }

    /// <summary>
    /// 短期ゴールを実行する。ワーカーの継続セッションは枠組み＋長期ゴールの版に
    /// 紐づき、同じゴールの再実行でも次の短期ゴールでも前回までの作業文脈を
    /// 引き継いで再開する（Issue #29）。feasibilityDirective はゴールの実現可能性の
    /// 申告への判断（却下理由・修正後のゴールなど）を添える指示で、プロンプトへ
    /// そのまま載せる（Issue #27、#30 で再定義）。
    /// 継続セッションが実行時エラーで使えない場合は、その回だけ従来の単発
    /// セッション（ExecuteOneShotAsync）へフォールバックして止めない。
    /// </summary>
    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin("ワーカー", "実行");
        using var lease = await _session.AcquireAsync(cancellationToken);
        try
        {
            return await ExecuteWithSessionAsync(
                lease, goal, feasibilityDirective, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease.Invalidate();
            _runtime.Observer.OnDiagnosticLog(
                $"ワーカーの継続セッションでエラーのため、この回は単発セッションで実行します: {ex.Message}");
            return await ExecuteOneShotAsync(
                goal, feasibilityDirective, cancellationToken);
        }
    }

    /// <summary>
    /// ワーカーの継続セッションで実行する。セッションが新規なら初回
    /// ターンのフルプロンプト、同じゴールの継続ならやり直しや申告への判断を伝える
    /// 継続メッセージ、次のゴールなら文脈引き継ぎを前提に新しいゴールを提示する
    /// メッセージで再開する。実行後はセッションを保存する。セッションログの
    /// 種別は execute（初回）／execute-continue（同一ゴール継続）／
    /// execute-next-goal（次ゴール）とし、単発セッションと区別できるようにする。
    /// </summary>
    private async Task<ExecutionResult> ExecuteWithSessionAsync(
        WorkerSession.Lease lease,
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        var kind = await lease.EnsureAsync(goal, cancellationToken);
        var recorder = lease.Recorder;
        recorder.BeginNewAttempt();
        var knowledgeSection = _runtime.KnowledgeSectionFor(
            KnowledgeRole.Worker, _session.KnowledgeKey);
        var prompt = kind switch
        {
            WorkerSessionKind.New => BuildWorkerFullPrompt(
                goal, lease.ToolNotes, knowledgeSection, feasibilityDirective),
            WorkerSessionKind.SameGoal => BuildWorkerContinuationPrompt(
                goal, knowledgeSection, feasibilityDirective),
            _ => BuildWorkerNextGoalPrompt(
                goal, lease.ToolNotes, knowledgeSection, feasibilityDirective),
        };
        ObservedAgentRun run;
        try
        {
            run = await _runtime.Executor.RunObservedAsync(
                lease.Agent, lease.Session, prompt,
                kind switch
                {
                    WorkerSessionKind.New => "execute",
                    WorkerSessionKind.SameGoal => "execute-continue",
                    _ => "execute-next-goal",
                },
                "Executor",
                WorkerPrompts.WorkerCompactionMarker, CompactionRole.Worker,
                includeScopeTotal: true, cancellationToken,
                // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
                onCompactionDetected: _ => _session.ForgetKnowledgeDistribution());
        }
        catch (OperationCanceledException)
        {
            // 中断されたターンは履歴が中途半端になりうるため、メモリ上のセッションを
            // 破棄して、次回は最後に保存できた状態から復元し直す（ファイルは残す）
            lease.Invalidate();
            throw;
        }
        await lease.SaveAsync(cancellationToken);
        var steps = recorder.Steps.ToList();
        if (run.CompactionDetected)
        {
            // 圧縮は呼び出しの冒頭で起きるため、ステップ列の先頭にマーカーを置く
            steps.Insert(0, CompactionMarker.CreateStep(
                run.CompactionSummaryInputTokens, run.PostCompactionInputTokens));
        }
        return ParseExecutionResult(
            AgentResponseText.ExtractFinalText(run.Response), run.Usage, steps);
    }

    private string BuildWorkerFullPrompt(
        ShortTermGoal goal, IReadOnlyList<string> toolNotes,
        string knowledgeSection, string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge($"""
            次の短期ゴールを実行してください。成果物は目的に沿う形にし、非ゴールに
            踏み込まないでください。作業が終わったら、完了前に自分の作業を目的と
            狙いに照らして自己確認し、品質の確認と修正も作業の中で済ませてください
            （後段の検証者は方向の逸脱だけを確認し、品質の合否は判定しません）。
            {(string.IsNullOrWhiteSpace(feasibilityDirective) ? string.Empty : $"""
            - ゴールの実現可能性に関する指示（プランナーの判断）:
            {feasibilityDirective}
            """)}
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, _framework)}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 使うスキル: {goal.SkillName ?? "（指定なし）"}
            - 予算ステップ数: {goal.BudgetSteps}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            """, knowledgeSection);

    /// <summary>
    /// ワーカーの同一ゴール継続ターン用メッセージ。前回の作業内容・読み込んだ
    /// ファイル・成果物はセッションの文脈に残っている前提で、やり直しや
    /// 実現可能性の判断だけを伝える。読み直しや再抽出を繰り返させないことも
    /// 明記する。実現可能性の判断後は、履歴内の旧ゴール・旧スキルと矛盾しないよう
    /// 現在のゴールとスキルを明示する（Issue #29）。
    /// </summary>
    private static string BuildWorkerContinuationPrompt(
        ShortTermGoal goal, string knowledgeSection,
        string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge(!string.IsNullOrWhiteSpace(feasibilityDirective)
            ? $"""
                ゴールの実現可能性に関する指示（プランナーの判断）:
                {feasibilityDirective}
                現在の短期ゴールは次のとおりです（履歴内の旧いゴールの記述よりこちらを優先してください）:
                - 件名: {goal.Title}
                - 狙い: {goal.Rationale}
                - 期待する成果物: {goal.ExpectedArtifact}
                - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}
                前回の作業内容・読み込んだファイル・作成した成果物は、このセッションの
                文脈に残っています。読み直しや再抽出は繰り返さず、上記の判断に従って
                作業を進めてください。作業が終わったら、完了前に自分の作業を目的と
                狙いに照らして自己確認し、結果を所定のJSON形式で返してください。
                """
            : """
                上司役の応答により、この短期ゴールを再実行します。
                前回の作業内容・読み込んだファイル・作成した成果物は、このセッションの
                文脈に残っています。最初からやり直したり、同じファイルの読み直しや
                再抽出を繰り返したりせず、現状を確認したうえで必要な作業だけを行って
                ください。作業が終わったら、完了前に自分の作業を目的と狙いに照らして
                自己確認し、結果を所定のJSON形式で返してください。
                """, knowledgeSection);

    /// <summary>
    /// 前ゴールまでの文脈を引き継いだ次の短期ゴールの初回メッセージ（Issue #29）。
    /// 棚卸しや現状把握をやり直させず、変化した分だけ確認させる。新しいゴールの
    /// 内容・現在のスキル（履歴内の旧スキル記述と矛盾しないよう明示）を提示する。
    /// </summary>
    private string BuildWorkerNextGoalPrompt(
        ShortTermGoal goal, IReadOnlyList<string> toolNotes,
        string knowledgeSection, string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge($"""
            前の短期ゴールまでの作業文脈（読み込んだファイル、棚卸し結果、作成した
            成果物の状態）は、このセッションに引き継がれています。現状把握や棚卸しを
            最初からやり直したり、同じファイルの読み直し・再抽出を繰り返したりせず、
            変化した分だけ確認して、次の短期ゴールを実行してください。成果物は目的に
            沿う形にし、非ゴールに踏み込まないでください。作業が終わったら、完了前に
            自分の作業を目的と狙いに照らして自己確認し、品質の確認と修正も作業の中で
            済ませてください。
            {(string.IsNullOrWhiteSpace(feasibilityDirective) ? string.Empty : $"""
            - ゴールの実現可能性に関する指示（プランナーの判断）:
            {feasibilityDirective}
            """)}
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, _framework)}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}（履歴内の旧いスキルの記述よりこちらを優先してください）
            - 予算ステップ数: {goal.BudgetSteps}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            作業が終わったら、結果を所定のJSON形式で返してください。
            """, knowledgeSection);

    /// <summary>実行応答（JSON）を ExecutionResult へ変換する。解釈できない場合は失敗として返す。</summary>
    private static ExecutionResult ParseExecutionResult(
        string text, TokenUsage usage, IReadOnlyList<AttemptStep> steps)
    {
        var dto = MafJson.Parse<ExecutionDto>(text);
        if (dto is null)
        {
            // パース不能な実行結果は「失敗」として返し、確認待ちへ倒す
            return new ExecutionResult(
                Succeeded: false,
                Summary: $"実行結果の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}",
                Evidence: Array.Empty<string>(),
                Usage: usage,
                Steps: steps);
        }
        var declarations = (dto.InfeasibleGoal ?? dto.InfeasibleCriteria)?
            .Where(d => !string.IsNullOrWhiteSpace(d.Target ?? d.Criterion))
            .Select(d => new CriteriaInfeasibilityDeclaration
            {
                Criterion = (d.Target ?? d.Criterion)!.Trim(),
                Reason = d.Reason?.Trim() ?? string.Empty,
            })
            .ToList();
        return new ExecutionResult(
            dto.Succeeded, dto.Summary, dto.Evidence, usage, steps,
            declarations is { Count: > 0 } ? declarations : null);
    }


    /// <summary>
    /// 従来の単発実行。継続セッションが使えない場合のフォールバックとして残す。
    /// 毎回新しいセッションで、フルプロンプトから実行する。
    /// </summary>
    private async Task<ExecutionResult> ExecuteOneShotAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        var stepRecorder = new StepRecorder();
        // 記録のたびにライブ更新イベントへ中継する（画面がサイクル完了を待たずに追えるように）
        stepRecorder.StepRecorded = _runtime.Observer.OnStepRecorded;
        var (instructions, tools, toolNotes) = await _agentFactory.BuildPartsAsync(
            goal, stepRecorder, cancellationToken);
        var prompt = BuildWorkerFullPrompt(goal, toolNotes,
            _runtime.KnowledgeSectionFor(KnowledgeRole.Worker, MafAgentRuntime.OneShotKnowledgeKey()),
            feasibilityDirective);
        var (text, usage) = await _runtime.RunOnceAsync(
            "execute", "Executor", instructions, prompt, cancellationToken,
            _runtime.Settings.ResolvedReasoningEffortWorker, tools);
        return ParseExecutionResult(text, usage, stepRecorder.Steps);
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
