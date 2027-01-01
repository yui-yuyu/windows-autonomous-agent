using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Worker;

/// <summary>
/// 準備済みのセッションでワーカーの１ターンを実行する（Issue #53 続き）。
/// 新規・同一ゴールの継続・次のゴールへの引き継ぎに応じて、
/// WorkerPrompts の文面と観測用の呼び出し種別を切り替える。
/// </summary>
internal sealed class WorkerTurnHandler
{
    private readonly AgentSettings _settings;
    private readonly AgentCallExecutor _executor;
    private readonly GoalFramework _framework;

    internal WorkerTurnHandler(
        AgentSettings settings, AgentCallExecutor executor, GoalFramework framework)
    {
        _settings = settings;
        _executor = executor;
        _framework = framework;
    }

    internal async Task<ExecutionResult> HandleAsync(
        WorkerTurnContext context, CancellationToken cancellationToken)
    {
        var prepared = context.Prepared;
        var goal = context.Goal;
        var feasibilityDirective = context.FeasibilityDirective;
        var knowledgeSection = context.KnowledgeSection;
        var kind = prepared.Kind;
        var purposeSection = MafPromptSections.PurposeSection(
            _settings, _framework);
        var workFoldersLine = _settings.ResolvedWorkFolders.PromptLine();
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
        var run = await _executor.RunObservedAsync(
            prepared.Agent, prepared.Session, prompt,
            kind.ToAgentCallKind(),
            WorkerPrompts.CompactionMarker, CompactionRole.Worker,
            includeScopeTotal: true, cancellationToken,
            // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
            onCompactionDetected: _ => context.Distribution.Forget());
        return WorkerResponseParser.ProjectResult(prepared, run);
    }
}
