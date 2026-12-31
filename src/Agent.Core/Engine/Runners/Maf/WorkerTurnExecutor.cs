using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// 準備済みのセッションでワーカーの１ターンを実行する（Issue #53 続き）。
/// 新規・同一ゴールの継続・次のゴールへの引き継ぎに応じて、
/// WorkerPrompts の文面と観測用の呼び出し種別を切り替える。
/// </summary>
internal sealed class WorkerTurnExecutor
{
    private readonly AgentSettings _settings;
    private readonly AgentCallExecutor _executor;
    private readonly GoalFramework _framework;

    internal WorkerTurnExecutor(
        AgentSettings settings, AgentCallExecutor executor, GoalFramework framework)
    {
        _settings = settings;
        _executor = executor;
        _framework = framework;
    }

    internal Task<ObservedAgentRun> ExecuteAsync(
        WorkerSession.PreparedSession prepared, ShortTermGoal goal,
        string? feasibilityDirective, string knowledgeSection,
        Action onCompactionDetected, CancellationToken cancellationToken)
    {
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
        return _executor.RunObservedAsync(
            prepared.Agent, prepared.Session, prompt,
            kind.ToAgentCallKind(),
            WorkerPrompts.CompactionMarker, CompactionRole.Worker,
            includeScopeTotal: true, cancellationToken,
            // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
            onCompactionDetected: _ => onCompactionDetected());
    }
}
