using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Engine.Diagnostics;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Runners.Maf.Worker;

/// <summary>
/// ワーカー用エージェントの生成（Issue #53 続き）。材料収集（スキル探索、
/// ツール組み立て、スキル本文・ツールスキル本文の読み込み、計測申告）と
/// エージェント生成だけを担い、文面は Worker/WorkerPrompts へ材料を
/// 渡して受け取る。インスタンスは枠組みごとに、組み立て側（レジストリの
/// ファクトリ）がセッションと一緒に作って WorkerSession へ注入する。
/// </summary>
internal sealed class WorkerAgentFactory
{
    private readonly AgentSettings _settings;
    private readonly ToolSetup? _toolSetup;
    private readonly KnowledgeStore _knowledge;
    private readonly MafAgentFactory _agents;
    private readonly GoalFramework _framework;

    internal WorkerAgentFactory(
        AgentSettings settings, ToolSetup? toolSetup, KnowledgeStore knowledge,
        MafAgentFactory agents, GoalFramework framework)
    {
        _settings = settings;
        _toolSetup = toolSetup;
        _knowledge = knowledge;
        _agents = agents;
        _framework = framework;
    }

    internal WorkerToolSelection ResolveTools(ShortTermGoal goal) =>
        WorkerToolSelection.Resolve(goal, _settings.ResolvedSkillsRoot, _toolSetup);

    /// <summary>
    /// ワーカー用エージェントを作る。store=false 構成＋CompactionProvider
    /// （要約圧縮）付き。
    /// </summary>
    internal async Task<(AIAgent Agent, IReadOnlyList<string> ToolNotes)> CreateAsync(
        WorkerToolSelection selection, StepRecorder stepRecorder,
        CancellationToken cancellationToken)
    {
        var (instructions, tools, toolNotes) = await BuildPartsAsync(
            selection, stepRecorder, cancellationToken);
        var agent = _agents.CreateAgent(
            AgentNames.Worker, instructions, tools,
            _settings.ResolvedReasoningEffortWorker, WorkerPrompts.SummarizationPrompt);
        return (agent, toolNotes);
    }

    /// <summary>
    /// ワーカーの指示とツール一式を組み立てる。
    /// 継続セッションでも実行ごとに組み立てる。
    /// </summary>
    private async Task<(string Instructions, IList<AITool>? Tools, IReadOnlyList<string> ToolNotes)>
        BuildPartsAsync(
            WorkerToolSelection selection, StepRecorder stepRecorder,
            CancellationToken cancellationToken)
    {
        var workRoot = _settings.ResolvedWorkRoot;
        var skill = selection.Skill;
        var fileTools = FrameworkWorkspace.CreateScopedFileTools(
            _settings.ResolvedWorkFolders, workRoot,
            _settings.ResolvedFrameworksRoot, _framework);
        var context = new ToolExecutionContext(
            KnowledgeRole.Worker, _knowledge, fileTools, _framework, stepRecorder,
            Approvals: _toolSetup?.Approvals);
        var tools = ToolSetFactory.Build(context, CliToolDescriptors.Create(selection.CliIds, _toolSetup));

        // スキルが指定されていれば、そのスキル本文（手順）を指示に含める（段階的開示の2段目）。
        string? skillBody = null;
        if (skill is not null)
        {
            skillBody = await SkillLoader.LoadBodyOnlyAsync(skill, cancellationToken);
            TimingScope.AddInstructionPart("スキル本文", skillBody.Length);
        }

        // ツール基準スキル: 実際に渡されたCLIツールについてだけ、そのツールの
        // 使い方（ツールスキル本文）を指示へ追加する（許可外・未配置の分は載らない）。
        var toolSkillBodies = new List<(string ToolId, string Body)>();
        foreach (var toolId in selection.CliIds)
        {
            var toolSkillBody = await ToolSkillLoader.LoadBodyOnlyAsync(
                _settings.ResolvedSkillsRoot, toolId, cancellationToken);
            if (toolSkillBody is not null)
            {
                TimingScope.AddInstructionPart("ツールスキル本文", toolSkillBody.Length);
                toolSkillBodies.Add((toolId, toolSkillBody));
            }
        }

        var instructions = WorkerPrompts.ComposeInstructions(
            selection.CliIds.Count > 0, skill?.Name, skillBody, toolSkillBodies);
        return (instructions, tools, selection.ToolNotes);
    }

}
